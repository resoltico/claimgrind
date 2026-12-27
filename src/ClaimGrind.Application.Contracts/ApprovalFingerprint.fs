namespace ClaimGrind.Application.Contracts

open System
open System.Buffers.Binary
open System.Buffers.Text
open System.Globalization
open System.Security.Cryptography
open System.Text
open ClaimGrind.Domain

/// Identifies one exact request by one person. An approval signs it, so the approval fits no other. For
/// a read it covers the filters, not the page: one approval lets the person turn the pages.
[<Struct>]
type ApprovalFingerprint = private ApprovalFingerprint of string

/// The writer, the web server and the command line compute the same fingerprint here. Its form is a
/// contract between them: another form needs another label.
module ApprovalFingerprint =
    [<Literal>]
    let private Label = "claimgrind/step-up/1"

    /// Tells the proof of an approved read from everything else the installation's keys may protect.
    [<Literal>]
    let private ReadProofLabel = "claimgrind/approved-read/1"

    /// The text an approval carries: 32 bytes as unpadded base64url.
    let text (ApprovalFingerprint value) = value

    let matches (candidate: string) (ApprovalFingerprint expected) =
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes candidate,
            Encoding.UTF8.GetBytes expected
        )

    [<RequireQualifiedAccess>]
    type private Value =
        | Missing
        | Text of string
        | Integer of int64
        | Boolean of bool
        | Clear
        | CaseReference of string
        | CaseId of Guid
        | Installation

    let private uuid (value: Guid) = value.ToString "D"

    let private integer (value: int64) =
        value.ToString CultureInfo.InvariantCulture

    /// The kind keeps values apart that share their text, such as the number 1 and the text "1".
    let private encoded =
        function
        | Value.Missing -> 0uy, ""
        | Value.Text value -> 1uy, value
        | Value.Integer value -> 2uy, integer value
        | Value.Boolean value -> 3uy, (if value then "true" else "false")
        | Value.Clear -> 4uy, ""
        | Value.CaseReference value -> 5uy, value
        | Value.CaseId value -> 6uy, uuid value
        | Value.Installation -> 7uy, ""

    /// Every field states its name, kind and length, and the count of fields comes first, so no two
    /// lists of fields have the same bytes.
    let private form (label: string) (fields: (string * Value) list) =
        use bytes = new IO.MemoryStream()

        let count (value: int) =
            let encoded = Array.zeroCreate<byte> 4
            BinaryPrimitives.WriteUInt32BigEndian(encoded.AsSpan(), uint32 value)
            bytes.Write encoded

        let framed (value: string) =
            let encoded = Encoding.UTF8.GetBytes value
            count encoded.Length
            bytes.Write encoded

        framed label
        count fields.Length

        for name, value in fields do
            let kind, value = encoded value
            framed name
            bytes.WriteByte kind
            framed value

        bytes.ToArray()

    let private digest fields =
        form Label fields
        |> SHA256.HashData
        |> Base64Url.EncodeToString
        |> ApprovalFingerprint

    let private requester (installation: Guid) person =
        let kind, issuer, subject = PrincipalKey.parts person

        [
            "installation", Value.Text(uuid installation)
            "person.kind", Value.Text(Vocabulary.token PrincipalKind.vocabulary kind)
            "person.issuer", Value.Text issuer
            "person.subject", Value.Text subject
        ]

    let private case =
        function
        | CaseSelector.Reference reference -> Value.CaseReference reference
        | CaseSelector.Id id -> Value.CaseId(CaseId.value id)

    let private optional create =
        Option.map create >> Option.defaultValue Value.Missing

    let private binding =
        let target kind selector id revision review =
            [
                "target.kind", Value.Text kind
                "target.case", selector
                "target.id", optional (uuid >> Value.Text) id
                "target.revision", optional Value.Integer revision
                "target.review", optional Value.Text review
            ]

        let child kind selector current =
            target kind (case selector) (Option.map fst current) (Option.map snd current) None

        function
        | OperationBinding.CaseNew revision -> target "case" Value.Missing None (Some revision) None
        | OperationBinding.Case(selector, revision, review) ->
            target "case" (case selector) None (Some revision) review
        | OperationBinding.Payment(selector, id) -> target "payment" (case selector) id None None
        | OperationBinding.Work(selector, revision) ->
            target "work" (case selector) None (Some revision) None
        | OperationBinding.Note(selector, id) -> target "note" (case selector) id None None
        | OperationBinding.Attachment(selector, id) ->
            target "attachment" (case selector) id None None
        | OperationBinding.Party(selector, current) -> child "party" selector current
        | OperationBinding.Link(selector, id) -> target "link" (case selector) id None None
        | OperationBinding.Reminder(selector, current) -> child "reminder" selector current
        | OperationBinding.People(id, revision) ->
            target "person" Value.Missing id (Some revision) None

    let private input =
        function
        | InputValue.Text value -> Value.Text value
        | InputValue.Integer value -> Value.Integer value
        | InputValue.Boolean value -> Value.Boolean value
        | InputValue.Null -> Value.Clear
        | InputValue.RelatedCase selector
        | InputValue.GrantScope(GrantTarget.Case selector) -> case (CaseSelector.authored selector)
        | InputValue.GrantScope GrantTarget.Installation -> Value.Installation

    let private values prefix (inputs: Map<TaskInputId, InputValue>) =
        let fields =
            inputs
            |> Map.toList
            |> List.map (fun (id, value) -> prefix + TaskInputId.token id, input value)
            |> List.sortWith (fun (left, _) (right, _) -> String.CompareOrdinal(left, right))

        (prefix + "count", Value.Integer(int64 fields.Length)) :: fields

    let private collections (inputs: InputMap) =
        inputs.Collections
        |> Map.toList
        |> List.map (fun (collection, rows) -> TaskCollectionId.key collection, rows)
        |> List.sortWith (fun (left, _) (right, _) -> String.CompareOrdinal(left, right))
        |> List.collect (fun (collection, rows) ->
            (collection + ".rows", Value.Integer(int64 rows.Length))
            :: (rows
                |> List.mapi (fun index row ->
                    values $"{collection}[{integer (int64 index)}]." row.Values)
                |> List.concat))

    let ofRequest
        (installation: Guid)
        (person: PrincipalKey)
        (operation: OperationId)
        (command: TaskId)
        (target: Binding)
        (inputs: InputMap)
        =
        requester installation person
        @ [
            "operation", Value.Text(uuid (OperationId.value operation))
            "command", Value.Text(TaskId.token command)
        ]
        @ binding (OperationSubmission.rawBinding target)
        @ values "inputs." inputs.Values
        @ collections inputs
        |> digest

    /// A request whose inputs were refused at admission can never be recorded and has none.
    let ofSubmission installation person (submission: OperationSubmission) =
        match OperationId.create submission.OperationId, submission.Operation with
        | Some operation, Ok submitted ->
            Some(
                ofRequest
                    installation
                    person
                    operation
                    submission.Task
                    submitted.Binding
                    submitted.Inputs
            )
        | _ -> None

    /// The filters as the client wrote them, before any is resolved. The page is not among them.
    let private trail (request: DisclosureTrailRequest) =
        let instant (value: DateTimeOffset) =
            value
                .ToUniversalTime()
                .ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)
            |> Value.Text

        let date = CalendarDate.format >> Value.Text

        [
            "read", Value.Text(QueryTaskId.key QueryTaskId.DisclosureTrail)
            "filters.actorId", optional (ActorId.value >> uuid >> Value.Text) request.ActorId
            "filters.caseId", optional (CaseId.value >> Value.CaseId) request.CaseId
            "filters.caseReference",
            optional (CaseReference.format >> Value.CaseReference) request.CaseReference
            "filters.kind",
            optional (Vocabulary.token DisclosureKind.vocabulary >> Value.Text) request.Kind
            "filters.from", optional instant request.From
            "filters.until", optional instant request.Until
            "filters.fromDate", optional date request.FromDate
            "filters.throughDate", optional date request.ThroughDate
        ]

    /// The provider sees the fingerprint, and few different filters exist. The approval's ID, which
    /// the client draws at random, keeps the provider from finding them by trying.
    let ofTrail installation person (approval: Guid) request =
        requester installation person
        @ [ "approval", Value.Text(uuid approval) ]
        @ trail request
        |> digest

    /// What the installation signs so that the person may read on until `ends` without another approval.
    let trailProof installation person request (ends: DateTimeOffset) =
        requester installation person
        @ trail request
        @ [ "ends", Value.Integer(ends.ToUnixTimeSeconds()) ]
        |> form ReadProofLabel
