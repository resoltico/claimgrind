module ClaimGrind.Tests.OperationSubmissionTests

open System.Text
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Wire

let private decode text =
    Codec.decode 65536 OperationSubmissionCodecs.submission (Encoding.UTF8.GetBytes(text: string))

let private accepted =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private amend values =
    """{"operationId":"019aa6a0-0000-7000-8000-000000000001","task":"case.amendRegistration","binding":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":"CC-J808-33PT-YZG0-D806-29"},"expectedRevision":1},"inputs":{REPLACE}}"""
        .Replace("REPLACE", values)

[<Tests>]
let tests =
    testList
        "declared operation submissions"
        [
            testCase
                "missing declared choices use a choice violation through submission admission"
                (fun () ->
                    let needsChoice (input: TaskInputDeclaration) =
                        input.Source = InputSource.Authored
                        && (input.Mode = TaskInputMode.Required || not input.Clearable)
                        && ((TaskChoiceId.ofInput input.Input).IsSome
                            || input.ChoicesFrom.IsSome
                            || input.Atom = TaskAtom.Boolean)

                    let mutable checkedInputs = 0

                    for task in TaskDeclarations.all |> List.choose _.Ledger do
                        let check (declared: TaskInputDeclaration) values =
                            match
                                OperationSubmission.assemble
                                    {
                                        OperationId = System.Guid.CreateVersion7()
                                        Task = task.Id
                                        Binding = OperationBinding.CaseNew 0L
                                        Inputs = values
                                    }
                            with
                            | Error(SubmissionProblem.Rejected(Refusal.InvalidInput issues)) ->
                                let target =
                                    match declared.Input with
                                    | TaskInputId.Target target -> target
                                    | TaskInputId.Scope -> InputTarget.Scope
                                    | input -> failtestf "Unexpected choice input %A" input

                                let actual =
                                    issues
                                    |> InputIssues.toList
                                    |> List.filter (fun issue -> issue.Target = target)

                                Expect.isNonEmpty
                                    actual
                                    $"A cleared choice is refused for {task.Id} and {declared.Input}"

                                for issue in actual do
                                    Expect.equal
                                        issue.Violation
                                        Violation.ChoiceRequired
                                        "Choice-specific refusal"

                                checkedInputs <- checkedInputs + 1
                            | result ->
                                failtestf
                                    "Expected a declared choice refusal for %A: %A"
                                    task.Id
                                    result

                        for input in task.Inputs |> List.filter needsChoice do
                            check input (Map.ofList [ input.Input, SubmissionValue.Clear ])

                        for collection in task.Collections do
                            for input in collection.Inputs |> List.filter needsChoice do
                                let row = Map.ofList [ input.Input, SubmissionValue.Clear ]

                                check
                                    input
                                    (Map.ofList
                                        [
                                            TaskCollectionId.input collection.Collection,
                                            SubmissionValue.Rows [ row ]
                                        ])

                    Expect.isGreaterThan
                        checkedInputs
                        0
                        "The gate inspected actual declared choices")
            testCase "case list wire order preserves omission and explicit reference" (fun () ->
                let read text =
                    Codec.decode
                        65536
                        RequestCodecs.caseListRequest
                        (Encoding.UTF8.GetBytes(text: string))
                    |> accepted
                    |> _.Filter

                let omitted = read """{"limit":50,"view":"DUE_TODAY"}"""
                let specified = read """{"limit":50,"view":"DUE_TODAY","order":"REFERENCE"}"""
                Expect.isNone omitted.Order "The decoder leaves omission intact"

                Expect.equal
                    (CaseListFilter.effectiveOrder omitted)
                    CaseListOrder.NextReminder
                    "The view owns its default"

                Expect.equal
                    (CaseListFilter.effectiveOrder specified)
                    CaseListOrder.Reference
                    "An explicit reference order wins")

            testCase
                "noneditable UPDATE seeds remain dormant while required fixed selections stay exact"
                (fun () ->
                    let work = (TaskDeclarations.describe "work.update").Ledger |> Option.get

                    let responsible =
                        TaskInputId.Target(InputTarget.Field BusinessField.ResponsibleActor)

                    let summary =
                        TaskInputId.Target(InputTarget.Field BusinessField.HandlingSummary)

                    for display in
                        [
                            SubmissionValue.Text "10000000-0000-4000-8000-000000000001"
                            SubmissionValue.Clear
                        ] do
                        let fixedValues =
                            SubmissionAssembly.fixedInputs
                                work
                                [ summary ]
                                (Map.ofList [ responsible, display ])

                        Expect.isEmpty
                            fixedValues
                            "Availability cannot turn an UPDATE display seed into an assertion"

                        Expect.equal
                            (SubmissionAssembly.merge
                                [ summary ]
                                fixedValues
                                (Map.ofList [ summary, SubmissionValue.Text "Changed" ]))
                            (Map.ofList [ summary, SubmissionValue.Text "Changed" ])
                            "Summary-only intent remains summary-only"

                    let registration =
                        (TaskDeclarations.describe "people.register").Ledger |> Option.get

                    let subject = TaskInputId.Target InputTarget.PrincipalSubject
                    let selected = Map.ofList [ subject, SubmissionValue.Text "fixed-subject" ]

                    Expect.equal
                        (SubmissionAssembly.fixedInputs registration [] selected)
                        selected
                        "A required immutable selection is retained")
            testCase
                "opening leaves the reference to the server and an existing binding needs a positive revision"
                (fun () ->
                    let created =
                        """{"operationId":"019aa6a0-0000-7000-8000-000000000001","task":"case.open","binding":{"kind":"CASE","expectedRevision":0},"inputs":{"field:incidentDate":"2026-01-01","field:receivedDate":"2026-01-02","field:incidentCountry":"LV","field:policyNumber":"Claimant","field:insurerClaimReference":"Insurer","field:claimedAmount":"12.34","field:claimedCurrency":"EUR"}}"""

                    let submitted = decode created |> accepted

                    match submitted.Operation with
                    | Ok request ->
                        Expect.equal
                            request.Binding
                            (Binding.CaseNew Revision.zero)
                            "Creation basis"

                        Expect.isFalse
                            (Map.containsKey
                                (TaskInputId.Target(InputTarget.Field BusinessField.CaseReference))
                                request.Inputs.Values)
                            "Opening carries no authored reference"
                    | other -> failtestf "Expected creation: %A" other

                    let misplaced =
                        created.Replace(
                            """"expectedRevision":0""",
                            """"target":{"kind":"REFERENCE","caseReference":"CC-3HAX-KE16-X3FT-K51Q-82"},"expectedRevision":0"""
                        )

                    Expect.isError
                        (decode misplaced)
                        "A former binding target is refused even when every new input is present"

                    Expect.isOk
                        (decode (amend ""))
                        "The existing-target positive control admits its reviewed revision"

                    Expect.isError
                        (decode (
                            (amend "")
                                .Replace(""""expectedRevision":1""", """"expectedRevision":0""")
                        ))
                        "Existing targets cannot use a creation revision")
            testCase
                "well-typed grant target authoring yields precise issues while transport types remain closed"
                (fun () ->
                    let grant values =
                        """{"operationId":"019aa6a0-0000-7000-8000-000000000001","task":"people.grant","binding":{"kind":"PEOPLE","actorId":"10000000-0000-4000-8000-000000000001","expectedRevision":1},"inputs":{"input:role":"CASE_READER",REPLACE}}"""
                            .Replace("REPLACE", values)

                    let invalidReference =
                        grant
                            """"input:scope":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":"REF"}}"""

                    let issue =
                        decode invalidReference
                        |> accepted
                        |> OperationSubmission.syntax
                        |> Option.get
                        |> InputIssues.toList
                        |> List.exactlyOne

                    Expect.equal
                        issue.Target
                        (InputTarget.Field BusinessField.CaseReference)
                        "Shape admits the reference variant"

                    Expect.equal
                        issue.Violation
                        Violation.ReferenceFormat
                        "Core diagnoses malformed reference text"

                    for invalid in
                        [
                            """"input:scope":{"kind":"CASE"}"""
                            """"input:scope":{"kind":"INSTALLATION","target":{"kind":"REFERENCE","caseReference":"REF"}}"""
                            """"input:scope":{"kind":"CASE","target":{"kind":"ID","caseId":"bad-id"}}"""
                        ] do
                        Expect.isError
                            (decode (grant invalid))
                            "Closed transport rejects incomplete or mixed variants.")
            testCase
                "unknown and foreign authored keys are refused by the closed task map"
                (fun () ->
                    for key in [ "unknown"; "input:noteText" ] do
                        Expect.isError
                            (decode (amend ("\"" + key + "\":\"x\"")))
                            "No undeclared input reaches assembly")
            testCase "binding kind and task-specific selection members are closed" (fun () ->
                let original = amend ""

                Expect.isError
                    (decode (original.Replace("\"CASE\"", "\"WORK\"")))
                    "A foreign subject cannot supply a binding"

                Expect.isError
                    (decode (
                        original.Replace(
                            "\"expectedRevision\":1",
                            "\"expectedRevision\":1,\"paymentId\":\"10000000-0000-4000-8000-000000000001\""
                        )
                    ))
                    "Payment selection belongs only to removal")
            testCase "received can be cleared using its declared token" (fun () ->
                let submission = decode (amend "\"field:receivedDate\":null") |> accepted
                let operation = submission.Operation |> accepted
                let key = TaskInputId.Target(InputTarget.Field BusinessField.ReceivedDate)

                Expect.equal
                    (Map.tryFind key operation.Inputs.Values)
                    (Some InputValue.Null)
                    "Explicit clearing")
            testCase
                "omitted updates keep while declared clearable inputs retain explicit null"
                (fun () ->
                    let submission = decode (amend "\"field:policyNumber\":null") |> accepted

                    let operation = submission.Operation |> accepted

                    Expect.equal
                        operation.Inputs.Values
                        (Map.ofList
                            [
                                TaskInputId.Target(InputTarget.Field BusinessField.PolicyNumber),
                                InputValue.Null
                            ])
                        "Only the explicit null changes; other inputs remain omitted")
            testCase "input key order does not change the typed canonical-intent input" (fun () ->
                let first =
                    decode (
                        amend
                            "\"field:policyNumber\":\"PN-1\",\"field:insurerClaimReference\":\"Name\""
                    )
                    |> accepted
                    |> fun submission -> submission.Operation

                let second =
                    decode (
                        amend
                            "\"field:insurerClaimReference\":\"Name\",\"field:policyNumber\":\"PN-1\""
                    )
                    |> accepted
                    |> fun submission -> submission.Operation

                Expect.equal first second "Map ordering is not authored intent")
            testCase "grant-row issues retain the submitted ordinal" (fun () ->
                let text =
                    """{"operationId":"019aa6a0-0000-7000-8000-000000000001","task":"people.admit","binding":{"kind":"PEOPLE","expectedRevision":0},"inputs":{"input:principal.kind":"HUMAN","input:principal.issuer":"https://issuer.example/","input:principal.subject":"person","input:profile.displayName":"Name","input:grants":[{"input:role":"CASE_READER","input:scope":{"kind":"INSTALLATION"}},{"input:role":null,"input:scope":{"kind":"INSTALLATION"}}]}}"""

                match decode text |> accepted |> fun submission -> submission.Operation with
                | Error(Refusal.InvalidInput issues) ->
                    let issue = InputIssues.toList issues |> List.exactlyOne

                    Expect.equal
                        issue.Target
                        InputTarget.Role
                        "The row member is addressed directly"

                    Expect.equal
                        (issue.Row |> Option.map TaskRowTarget.ordinal)
                        (Some 1)
                        "The second submitted row is ordinal one"
                | other -> failtestf "Expected a row issue: %A" other)
            testCase "an offline draft requires real metadata before becoming executable" (fun () ->
                let draft =
                    {
                        SubmissionEnvelope.OperationId = None
                        Task = (TaskId.ofLiteral "case.amendRegistration")
                        Binding =
                            OperationBinding.Case(
                                CaseSelector.Reference "CC-J808-33PT-YZG0-D806-29",
                                None,
                                None,
                                None
                            )
                        Inputs =
                            Map.ofList
                                [
                                    TaskInputId.Target(
                                        InputTarget.Field BusinessField.PolicyNumber
                                    ),
                                    SubmissionValue.Text "PN-1"
                                ]
                    }

                Expect.isNone
                    (OperationSubmission.completeDraft draft)
                    "A draft has no executable defaults"

                Expect.equal
                    (OperationSubmission.syntaxDraft draft)
                    (Ok None)
                    "Authored syntax needs no invented metadata"

                let id = System.Guid.Parse "019aa6a0-0000-7000-8000-000000000001"

                Expect.isNone
                    (OperationSubmission.completeDraft { draft with OperationId = Some id })
                    "An operation ID does not invent a version"

                Expect.isSome
                    (OperationSubmission.completeDraft
                        { draft with
                            OperationId = Some id
                            Binding =
                                OperationBinding.Case(
                                    CaseSelector.Reference "CC-J808-33PT-YZG0-D806-29",
                                    Some 1L,
                                    None,
                                    None
                                )
                        })
                    "Real metadata completes the draft")
            testCase "empty authored values and paired exact money survive map assembly" (fun () ->
                let submission =
                    decode (
                        amend
                            "\"field:policyNumber\":\"\",\"field:incidentDescription\":null,\"field:claimedAmount\":\"12.3400\",\"field:claimedCurrency\":\"EUR\""
                    )
                    |> accepted

                let operation = submission.Operation |> accepted

                Expect.equal
                    operation.Inputs.Values
                    (Map.ofList
                        [
                            TaskInputId.Target(InputTarget.Field BusinessField.PolicyNumber),
                            InputValue.Text ""
                            TaskInputId.Target(InputTarget.Field BusinessField.IncidentDescription),
                            InputValue.Null
                            TaskInputId.Target(InputTarget.Field BusinessField.ClaimedAmount),
                            InputValue.Text "12.3400"
                            TaskInputId.Target(InputTarget.Field BusinessField.ClaimedCurrency),
                            InputValue.Text "EUR"
                        ])
                    "Omitted facts keep, null clears, authored text remains exact"

                Expect.isSome
                    (OperationSubmission.syntax submission)
                    "Core diagnoses empty authored name")
            testCase "sibling declaration issues retain both submitted row ordinals" (fun () ->
                let raw =
                    """{"operationId":"019aa6a0-0000-7000-8000-000000000001","task":"people.admit","binding":{"kind":"PEOPLE","expectedRevision":0},"inputs":{"input:principal.kind":"HUMAN","input:principal.issuer":"https://issuer.example/","input:principal.subject":"person","input:profile.displayName":"Name","input:grants":[{"input:role":null,"input:scope":{"kind":"INSTALLATION"}},{"input:role":null,"input:scope":{"kind":"INSTALLATION"}}]}}"""

                match (decode raw |> accepted).Operation with
                | Error(Refusal.InvalidInput issues) ->
                    Expect.equal
                        (InputIssues.toList issues
                         |> List.map (fun issue ->
                             issue.Target, issue.Row |> Option.map TaskRowTarget.ordinal))
                        [ InputTarget.Role, Some 0; InputTarget.Role, Some 1 ]
                        "Identical sibling failures retain distinct ordinals"
                | other -> failtestf "%A" other)
            testCase "semantic grant failures retain sibling ordinals in DATA and HUMAN" (fun () ->
                let raw =
                    """{"operationId":"019aa6a0-0000-7000-8000-000000000001","task":"people.admit","binding":{"kind":"PEOPLE","expectedRevision":0},"inputs":{"input:principal.kind":"HUMAN","input:principal.issuer":"https://issuer.example/","input:principal.subject":"person","input:profile.displayName":"Name","input:grants":[{"input:role":"CASE_READER","input:scope":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":""}}},{"input:role":"CASE_READER","input:scope":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":""}}}]}}"""

                let submission = decode raw |> accepted

                let issues =
                    OperationSubmission.syntax submission
                    |> Option.defaultWith (fun () -> failtest "Empty references must fail")

                let targets =
                    InputIssues.toList issues
                    |> List.map (fun issue -> TaskInputIssue.ofDomain issue)

                Expect.equal
                    (targets
                     |> List.map (fun value -> value.Row |> Option.map TaskRowTarget.ordinal))
                    [ Some 0; Some 1 ]
                    "Both identical authored errors retain their row"

                Expect.equal
                    (targets |> List.map _.Input)
                    [
                        TaskInputId.Target(InputTarget.Field BusinessField.CaseReference)
                        TaskInputId.Target(InputTarget.Field BusinessField.CaseReference)
                    ]
                    "Both representations address the declared token")
            testCase "partial money updates and out-of-range row targets are refused" (fun () ->
                Expect.isSome
                    (decode (amend "\"field:claimedAmount\":\"1.00\"")
                     |> accepted
                     |> OperationSubmission.syntax)
                    "Both coordinates of a selected money update are required"

                Expect.isNone
                    (TaskRowTarget.create TaskCollectionId.PeopleGrants -1)
                    "No negative submitted ordinal"

                Expect.isNone
                    (TaskRowTarget.create TaskCollectionId.PeopleGrants 48)
                    "The grant-row bound is enforced"

                Expect.equal
                    (TaskRowTarget.create TaskCollectionId.PeopleGrants 47
                     |> Option.map TaskRowTarget.ordinal)
                    (Some 47)
                    "The last supported row remains addressable")
            testCase
                "reviewed People and erasure preconditions are required exact integers"
                (fun () ->
                    let person expected =
                        """{"operationId":"019aa6a0-0000-7000-8000-000000000001","task":"people.disable","binding":{"kind":"PEOPLE","actorId":"10000000-0000-7000-8000-000000000001"""
                        + "\""
                        + expected
                        + """},"inputs":{}}"""

                    let erase expected =
                        """{"operationId":"019aa6a0-0000-7000-8000-000000000001","task":"case.erase","binding":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":"CASE-1"},"expectedRevision":1"""
                        + expected
                        + """},"inputs":{}}"""

                    for value in
                        [
                            ""
                            ",\"expectedRevision\":null"
                            ",\"expectedRevision\":0"
                            ",\"expectedRevision\":-1"
                            ",\"expectedRevision\":9007199254740992"
                            ",\"expectedRevision\":1.0"
                        ] do
                        Expect.isError
                            (decode (person value))
                            "Existing-person preconditions never mean current by omission"

                    Expect.isOk
                        (decode (person ",\"expectedRevision\":1"))
                        "Independent reviewed account input"

                    for value in
                        [
                            ""
                            ",\"erasureReviewToken\":null"
                            ",\"erasureReviewToken\":0"
                            ",\"erasureReviewToken\":9007199254740992"
                            ",\"erasureReviewToken\":\"\""
                        ] do
                        Expect.isError
                            (decode (erase value))
                            "Erasure requires a bounded string token"

                    Expect.isOk
                        (decode (erase ",\"erasureReviewToken\":\"synthetic-review\""))
                        "Independent review token")
            testCase
                "typed offline APIs preserve supplied People and erasure preconditions"
                (fun () ->
                    let id = System.Guid.Parse "019aa6a0-0000-7000-8000-000000000001"

                    let submitted task binding =
                        OperationSubmission.admit
                            {
                                SubmissionEnvelope.OperationId = id
                                Task = TaskId.ofLiteral task
                                Binding = binding
                                Inputs = Map.empty
                            }
                        |> Result.defaultWith (fun () -> failtest "Valid envelope shape")

                    let person revision =
                        submitted "people.enable" (OperationBinding.People(Some id, revision))

                    let case family =
                        submitted
                            "case.erase"
                            (OperationBinding.Case(
                                CaseSelector.Reference "CC-CFH6-9SPS-62Q5-QJRF-24",
                                1L,
                                None,
                                family
                            ))

                    for value in [ -1L; 0L; 9007199254740992L ] do
                        Expect.isSome
                            (OperationSubmission.syntax (person value))
                            "Invalid People metadata is retained"

                        let envelope =
                            {
                                SubmissionEnvelope.OperationId = id
                                Task = (TaskId.ofLiteral "people.enable")
                                Binding = OperationBinding.People(Some id, value)
                                Inputs = Map.empty
                            }

                        let submitted =
                            OperationSubmission.admit envelope
                            |> Result.defaultWith (fun () -> failtest "Typed envelope")

                        Expect.isSome
                            (OperationSubmission.syntax submitted)
                            "ActorPeople syntax checks reviewed revision"

                        let personDraft =
                            {
                                SubmissionEnvelope.OperationId = None
                                Task = (TaskId.ofLiteral "people.enable")
                                Binding = OperationBinding.People(Some id, Some value)
                                Inputs = Map.empty
                            }

                        Expect.isSome
                            (OperationSubmission.syntaxDraft personDraft
                             |> Result.defaultWith (fun _ -> failtest "People draft syntax"))
                            "Supplied draft People revision is checked"

                        let draft =
                            {
                                SubmissionEnvelope.OperationId = None
                                Task = (TaskId.ofLiteral "case.erase")
                                Binding =
                                    OperationBinding.Case(
                                        CaseSelector.Reference "CC-CFH6-9SPS-62Q5-QJRF-24",
                                        None,
                                        None,
                                        Some(if value = 0L then "" else String.replicate 156 "x")
                                    )
                                Inputs = Map.empty
                            }

                        Expect.isError
                            (OperationSubmission.syntaxDraft draft)
                            "Supplied draft family metadata is checked"

                    Expect.isNone
                        (OperationSubmission.syntax (person 1L))
                        "Positive existing revision"

                    Expect.isNone
                        (OperationSubmission.syntax (case (Some "synthetic-review")))
                        "Nonempty review token"

                    let missingReview =
                        OperationSubmission.admit
                            {
                                SubmissionEnvelope.OperationId = id
                                Task = TaskId.ofLiteral "case.erase"
                                Binding =
                                    OperationBinding.Case(
                                        CaseSelector.Reference "CC-CFH6-9SPS-62Q5-QJRF-24",
                                        1L,
                                        None,
                                        None
                                    )
                                Inputs = Map.empty
                            }
                        |> accepted

                    Expect.equal
                        missingReview.Operation
                        (Error(
                            Refusal.invalidInput (
                                InputTarget.ErasureReviewToken,
                                Violation.TextRequired
                            )
                        ))
                        "A typed complete erasure without its token cannot be submitted"

                    Expect.isError
                        (decode
                            """{"operationId":"019aa6a0-0000-7000-8000-000000000001","task":"case.erase","binding":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":"CC-CFH6-9SPS-62Q5-QJRF-24"},"expectedRevision":1},"inputs":{}}""")
                        "The public wire shape requires the erasure token"

                    let creation =
                        ClaimGrind.TestSupport.Submissions.create
                            "people.register"
                            id
                            (Binding.PeopleNew Revision.zero)
                            (Map.fold
                                (fun values key value -> Map.add key value values)
                                (ClaimGrind.TestSupport.Submissions.principal (
                                    PrincipalKey.human "https://issuer.example/" "person"
                                    |> accepted
                                ))
                                (ClaimGrind.TestSupport.Submissions.profile
                                    {
                                        DisplayName = "Person"
                                        DigestEmail = None
                                        Contact = None
                                    }))

                    Expect.isNone
                        (OperationSubmission.syntax creation)
                        "Creation zero remains valid"

                    for taskName, binding in
                        [
                            "people.register", OperationBinding.People(None, 1L)
                            "case.open", OperationBinding.CaseNew 1L
                        ] do
                        let declaration =
                            ClaimGrind.Domain.Tasks.Registry.findDeclaration (
                                TaskId.ofLiteral taskName
                            )
                            |> Option.get

                        match OperationSubmission.admitBinding declaration binding with
                        | Error(SubmissionProblem.Rejected(Refusal.InvalidInput issues)) ->
                            Expect.equal
                                (InputIssues.toList issues
                                 |> List.map (fun issue -> issue.Target, issue.Violation))
                                [ InputTarget.ExpectedRevision, Violation.ExpectedRevisionRange ]
                                "Creation revisions must be exactly zero before intent encoding"
                        | other -> failtestf "Nonzero creation binding was admitted: %A" other

                    let draft =
                        {
                            SubmissionEnvelope.OperationId = None
                            Task = (TaskId.ofLiteral "case.erase")
                            Binding =
                                OperationBinding.Case(
                                    CaseSelector.Reference "CC-CFH6-9SPS-62Q5-QJRF-24",
                                    None,
                                    None,
                                    None
                                )
                            Inputs = Map.empty
                        }

                    Expect.equal
                        (OperationSubmission.syntaxDraft draft)
                        (Ok None)
                        "Draft omission permits explicit acquisition")
        ]
