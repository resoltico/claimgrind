module ClaimGrind.Tests.CliDiagnosticTextTests

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System.Text
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ClaimGrind.Cli
open ClaimGrind.TestSupport

let private frame refusal =
    {
        Endpoint = Some(EndpointId.Actor(ActorEndpoint.Query QueryTaskId.CaseGet))
        OperationId = None
        Delivery = DeliveryState.Delivered
        Result =
            FrameResult.Reply(
                ClaimGrind.Tests.CliReplies.ofValue
                    Api.caseGet
                    (HumanReplies.read HumanCaseDocument.ofCore (Outcome.Rejected refusal)
                     |> RepresentationReply.Human)
            )
    }

let private assertTarget target identity violation code parameters =
    let refusal = Refusal.invalidInput (target, violation)
    let source = Frames.encode (frame refusal)
    let original = Array.copy source

    let parameters = Map.ofList parameters

    for language in LocalizationPolicy.languages do
        let rendered =
            ReplyText.bytes (RenderingContext.forLanguage language) (frame refusal)
            |> Encoding.UTF8.GetString

        let label = MessageCatalogs.render language identity Map.empty

        let message = MessageCatalogs.render language ("diagnostic." + code) parameters

        Expect.equal
            (rendered.Split('\n')[1])
            (label + ": " + message)
            "The exact localized target distinguishes the affected input"

        Expect.equal source original "Human rendering preserves the structured reply bytes"

        Expect.equal
            (Frames.decode source |> Result.map CliReplies.frameFacts)
            (Ok(CliReplies.frameFacts (frame refusal)))
            "Structured diagnostic target and typed parameters remain unchanged"

let private requiredNames () =
    for field, identity in
        [
            BusinessField.PolicyNumber, "field.policyNumber.label"
            BusinessField.InsurerClaimReference, "field.insurerClaimReference.label"
        ] do
        assertTarget (InputTarget.Field field) identity Violation.TextRequired "TEXT_REQUIRED" []

let private dates () =
    for field, identity in
        [
            BusinessField.IncidentDate, "field.incidentDate.label"
            BusinessField.ReceivedDate, "field.receivedDate.label"
        ] do
        assertTarget
            (InputTarget.Field field)
            identity
            Violation.CalendarDateRequired
            "CALENDAR_DATE_REQUIRED"
            []

let private principalAndPayment () =
    assertTarget
        InputTarget.PrincipalIssuer
        "field.principal.issuer.label"
        Violation.PrincipalFormat
        "PRINCIPAL_FORMAT"
        []

    assertTarget
        InputTarget.PrincipalSubject
        "field.principal.subject.label"
        Violation.TextRequired
        "TEXT_REQUIRED"
        []


let private remainingTargets () =
    assertTarget
        InputTarget.OperationId
        "field.operationId.label"
        Violation.OperationIdRequired
        "OPERATION_ID_REQUIRED"
        []

    assertTarget
        InputTarget.ExpectedRevision
        "field.expectedRevision.label"
        Violation.ExpectedRevisionRange
        "EXPECTED_REVISION_RANGE"
        []

    assertTarget InputTarget.Reason "field.reason.label" Violation.TextRequired "TEXT_REQUIRED" []

    assertTarget
        InputTarget.Limit
        "field.limit.label"
        (Violation.PageLimitRange 50)
        "PAGE_LIMIT_RANGE"
        [ "maximumPageSize", "50" ]

    assertTarget
        (InputTarget.Field BusinessField.PolicyNumber)
        "field.policyNumber.label"
        (Violation.TooLong 200)
        "TOO_LONG"
        [ "maximumCharacters", "200" ]

let private assertOptionalTarget refusal identity code =
    let source = Frames.encode (frame refusal)

    for language in LocalizationPolicy.languages do
        let rendered =
            ReplyText.bytes (RenderingContext.forLanguage language) (frame refusal)
            |> Encoding.UTF8.GetString

        let message = MessageCatalogs.render language ("diagnostic." + code) Map.empty

        let expected =
            identity
            |> Option.map (fun key ->
                MessageCatalogs.render language key Map.empty + ": " + message)
            |> Option.defaultValue message

        Expect.equal
            (rendered.Split('\n')[0])
            expected
            "Only actual diagnostic targets add a localized label"

        Expect.equal
            (Frames.decode source |> Result.map CliReplies.frameFacts)
            (Ok(CliReplies.frameFacts (frame refusal)))
            "The structured diagnostic is unchanged"

let private operationTimes () =
    let at = System.DateTimeOffset(2026, 11, 9, 12, 0, 0, System.TimeSpan.Zero)

    for refusal, code in
        [
            Refusal.OperationIdOutOfWindow(at, at.AddDays 1.0), "OPERATION_ID_OUT_OF_WINDOW"
            Refusal.OperationClockUnavailable(at, at.AddDays -1.0), "OPERATION_CLOCK_UNAVAILABLE"
        ] do
        for language in LocalizationPolicy.languages do
            let rendered =
                ReplyText.bytes (RenderingContext.forLanguage language) (frame refusal)
                |> Encoding.UTF8.GetString

            Expect.stringContains
                rendered
                (MessageCatalogs.render language ("diagnostic." + code) Map.empty)
                (code + " is readable in " + language)

[<Tests>]
let tests =
    testList
        "CLI diagnostic target text"
        [
            testCase
                "HUMAN access refusals preserve scope and give requester-specific guidance"
                (fun () ->
                    let advice refusal =
                        match HumanReplies.rejection (Refusal.Access refusal) with
                        | HumanRejection.Refused guidance -> guidance
                        | _ -> failtest "An access refusal must stay a refusal."

                    Expect.equal
                        (advice AccessRefusal.ResourceUnavailable).Message.MessageId
                        "diagnostic.RESOURCE_UNAVAILABLE"
                        "An undisclosed item remains opaque"

                    let role = advice (AccessRefusal.NotAuthorized Capability.ReadDisclosureTrail)

                    Expect.equal
                        role.Message.MessageId
                        "diagnostic.NOT_AUTHORIZED"
                        "The required role is public"

                    Expect.equal
                        role.Message.Arguments["required"]
                        (PresentedValue.Codes("role", [ "AUDITOR" ]))
                        "The core supplies Auditor"

                    for state, expected in
                        [
                            RequesterKind.FormerIdentity, "requesterState.FORMER_IDENTITY.meaning"
                            RequesterKind.SignInRequired, "requesterState.SIGN_IN_REQUIRED.meaning"
                            RequesterKind.Disabled, "requesterState.DISABLED.meaning"
                            RequesterKind.NotRegistered, "requesterState.NOT_REGISTERED.meaning"
                            RequesterKind.AccessPending, "requesterState.ACCESS_PENDING.meaning"
                            RequesterKind.NoRoles, "requesterState.NO_ROLES.meaning"
                        ] do
                        let result = advice (AccessRefusal.RequesterNotActive state)

                        Expect.equal
                            result.Message.MessageId
                            expected
                            "The full guidance names the next step"

                        Expect.isEmpty result.Message.Arguments "The state token is not spoken")
            testCase "CLI access refusals use the core's localized guidance" (fun () ->
                for language in LocalizationPolicy.languages do
                    let render =
                        DiagnosticText.refusalLines (RenderingContext.forLanguage language)
                        << Refusal.Access

                    let local key =
                        MessageCatalogs.render language key Map.empty

                    Expect.contains
                        (render AccessRefusal.ResourceUnavailable)
                        (local "diagnostic.RESOURCE_UNAVAILABLE")
                        "Item refusal stays opaque"

                    let role = MessageCatalogs.render language "role.AUDITOR.label" Map.empty

                    Expect.isTrue
                        (render (AccessRefusal.NotAuthorized Capability.ReadDisclosureTrail)
                         |> List.exists (fun text -> text.Contains role))
                        "Audit route names its role"

                    for state, expected in
                        [
                            RequesterKind.FormerIdentity, "requesterState.FORMER_IDENTITY.meaning"
                            RequesterKind.SignInRequired, "requesterState.SIGN_IN_REQUIRED.meaning"
                            RequesterKind.Disabled, "requesterState.DISABLED.meaning"
                            RequesterKind.NotRegistered, "requesterState.NOT_REGISTERED.meaning"
                            RequesterKind.AccessPending, "requesterState.ACCESS_PENDING.meaning"
                            RequesterKind.NoRoles, "requesterState.NO_ROLES.meaning"
                        ] do
                        let refusal = AccessRefusal.RequesterNotActive state

                        Expect.contains
                            (render refusal)
                            (local expected)
                            "The data fallback gives the localized next step"

                        let human =
                            ReplyText.bytes
                                (RenderingContext.forLanguage language)
                                (frame (Refusal.Access refusal))
                            |> Encoding.UTF8.GetString

                        Expect.stringContains human (local expected) "HUMAN and data paths agree")
            testCase
                "required claimant and insurer are distinguished in every language"
                requiredNames
            testCase "incident and notification dates are distinguished in every language" dates
            testCase
                "principal inputs and payment group use existing localized identities"
                principalAndPayment
            testCase
                "operation revision reason page and limit parameters retain their identity"
                remainingTargets
            testCase "cursor refusal uses its localized Core message" (fun () ->
                assertOptionalTarget Refusal.InvalidCursor None "INVALID_CURSOR")
            testCase "reversed report date identifies the localized upper bound" (fun () ->
                let refusal = Refusal.CaseDateRange CaseDateFilter.ReceivedThrough
                let wire = Frames.encode (frame refusal)

                Expect.equal
                    (Frames.decode wire |> Result.map CliReplies.frameFacts)
                    (Ok(CliReplies.frameFacts (frame refusal)))
                    "The refusal and field cross the native transport"

                for language, expected in
                    [
                        "en", "Set Received through to a date on or after its start date."
                        "ar", "اضبط تاريخ الاستلام حتى على تاريخ يوافق تاريخ البداية أو يأتي بعده."
                    ] do
                    let rendered =
                        ReplyText.bytes (RenderingContext.forLanguage language) (frame refusal)
                        |> Encoding.UTF8.GetString

                    Expect.equal
                        (rendered.Split('\n')[0])
                        expected
                        "The localized field is part of the core sentence")
            testCase
                "refusals over the time of an operation are readable in every language"
                operationTimes
            testCase "targetless refusal has no invented target" (fun () ->
                assertOptionalTarget
                    (Refusal.Access AccessRefusal.ResourceUnavailable)
                    None
                    "RESOURCE_UNAVAILABLE")
        ]

[<Tests>]
let accumulated =
    testCase "CLI prints every input issue in list order in every language" (fun () ->
        let values =
            [
                {
                    Target = InputTarget.Field BusinessField.PolicyNumber
                    Row = None
                    Violation = Violation.TextRequired
                }
                {
                    Target = InputTarget.Field BusinessField.InsurerClaimReference
                    Row = None
                    Violation = Violation.TextRequired
                }
            ]

        let refusal = values |> InputIssues.ofList |> Option.get |> Refusal.InvalidInput

        for language in LocalizationPolicy.languages do
            let lines =
                ReplyText.bytes (RenderingContext.forLanguage language) (frame refusal)
                |> Encoding.UTF8.GetString
                |> fun text -> text.Split('\n')

            let message = MessageCatalogs.render language "diagnostic.TEXT_REQUIRED" Map.empty

            for index, field in
                [ BusinessField.PolicyNumber; BusinessField.InsurerClaimReference ]
                |> List.indexed do
                let label =
                    MessageCatalogs.render language (FieldPresentation.labelId field) Map.empty

                Expect.equal
                    lines[index + 1]
                    (label + ": " + message)
                    "Each issue has its own localized line")


[<Tests>]
let nextAndConflicts =
    testList
        "CLI actionable refusal presentation"
        [
            testCase
                "recommended command arguments round trip through the actual shell grammar"
                (fun () ->
                    for raw in
                        [ "CC-NVJN-9VCD-PZVY-CKAX-07"; "R'Q"; "R$Q"; "R\\Q"; "R;Q"; "a b"; "" ] do
                        Expect.equal
                            (ShellTokenizer.split (CommandGrammar.quoteArgument raw))
                            (Ok [ raw ])
                            "The suggested argument remains literal")
            testCase
                "no-action refusals omit action tokens and access refusals name roles"
                (fun () ->
                    for language in LocalizationPolicy.languages do
                        let unchanged =
                            DiagnosticText.refusalLines
                                (RenderingContext.forLanguage language)
                                (Refusal.NoChanges)
                            |> String.concat "\n"

                        Expect.isFalse
                            (unchanged.Contains "NONE_REQUIRED" || unchanged.Contains "Action:")
                            "Do not print internal next-reminder tokens"

                        let access =
                            DiagnosticText.refusalLines
                                (RenderingContext.forLanguage language)
                                (Refusal.Access(AccessRefusal.NotAuthorized Capability.Steward))
                            |> String.concat "\n"

                        Expect.stringContains
                            access
                            (MessageCatalogs.render language "role.DATA_STEWARD.label" Map.empty)
                            "The exact policy-required role is named"

                        Expect.isFalse
                            (access.Contains "ASK_FOR_ACCESS" || access.Contains "cli.next.")
                            "The next step is localized prose")
            testCase
                "conflict retains fifty authors and continuation while details are opt-in"
                (fun () ->
                    let entries =
                        [
                            for number in 1..50 ->
                                {
                                    CaseTimelineEntry.OperationId =
                                        CaseFixtures.operationId (
                                            System.Guid.Parse(
                                                sprintf "5b359a73-77f5-7a54-9015-%012d" number
                                            )
                                        )
                                    Position =
                                        EffectPosition.create
                                            (CaseFixtures.sequence (int64 number))
                                            0
                                        |> Option.get
                                    OperationHash = CliReplyFixtures.receipt.Position.EntryHash
                                    Subject =
                                        Some
                                            {
                                                PartKind = PartKind.Case
                                                PartId =
                                                    CaseId.value CliReplyFixtures.snapshot.CaseId
                                                Revision = CaseFixtures.revision (int64 number)
                                                Task = TaskId.ofLiteral "case.amendRegistration"
                                            }
                                    RecordedAt =
                                        ClaimGrind.TestSupport.DomainInputs.workBasis.ObservedAt
                                    RecordedBy =
                                        let actor =
                                            CliReplyFixtures.receipt.RecordedBy
                                            |> AuthorityRef.actor
                                            |> Option.get

                                        { actor with
                                            DisplayName =
                                                DisplayName.Named(
                                                    ClaimGrind.TestSupport.DomainInputs.name (
                                                        sprintf "Editor %d" number
                                                    )
                                                )
                                        }
                                    Changes =
                                        if number = 1 then
                                            TimelineChanges.Withheld
                                        elif number = 2 then
                                            TimelineChanges.Erased
                                        else
                                            TimelineChanges.Disclosed
                                                {
                                                    Items =
                                                        [
                                                            TimelineChange.HandlingSummary
                                                                {
                                                                    Before = None
                                                                    After =
                                                                        Some(
                                                                            HandlingSummary.parse (
                                                                                sprintf
                                                                                    "Change %d"
                                                                                    number
                                                                            )
                                                                            |> CaseBuilders
                                                                                .accepted
                                                                        )
                                                                }
                                                        ]
                                                    Overview =
                                                        {
                                                            Event =
                                                                TimelineEvent.PartChanged
                                                                    PartKind.Case
                                                            ActivitySubject = None
                                                            Highlights = []
                                                        }
                                                }
                                }
                        ]

                    let refusal =
                        Refusal.RevisionConflict(
                            RevisionConflictInfo.at (CaseFixtures.revision 50L)
                            |> RevisionConflictInfo.explain (
                                ConflictChanges.Page
                                    {
                                        Basis =
                                            { ClaimGrind.TestSupport.DomainInputs.workBasis with
                                                TimeZoneId = "Europe/Riga"
                                            }
                                        Disclosure = HistoryDisclosure.Full
                                        Entries = entries
                                        NextCursor = Some "literal-cursor"
                                    }
                            )
                        )

                    let admitted =
                        CliReplies.humanExecute
                            {
                                ExecuteReply.OperationId =
                                    System.Guid.Parse "10000000-0000-7000-8000-000000000001"
                                Outcome = ExecuteResult.Rejected refusal
                            }

                    for details in [ false; true ] do
                        let text =
                            ReplyText.resultLinesWithDetails
                                details
                                (RenderingContext.forLanguage "en")
                                None
                                (FrameResult.Reply admitted)
                            |> String.concat "\n"

                        Expect.stringContains text "Editor 50" "Every supplied author is visible"

                        // 2026-08-31 12:00 UTC is 15:00 in Riga summer time.
                        Expect.stringContains
                            text
                            "15:00 +03:00"
                            "Conflict instants use the installation zone from the conflict basis"

                        Expect.isFalse
                            (text.Contains "+00:00")
                            "Conflict instants are never shown in UTC when the zone is known"

                        Expect.equal
                            (text.Contains "Change 50")
                            details
                            "Full differences follow the explicit details selection"

                        Expect.equal
                            (text.Contains(OperationId.format entries.Head.OperationId))
                            details
                            "Technical conflict identities follow the same details selection"

                    let supplied =
                        ScreenEntries.factScreen
                            [
                                {
                                    TitleId = "label.changes"
                                    EmptyMessageId = None
                                    Entries =
                                        [
                                            {
                                                Key = "future-server-change"
                                                LabelId = "label.after"
                                                Prominence = Prominence.Primary
                                                Value =
                                                    PresentedValue.Text
                                                        "SUPPLIED CLI CONFLICT VIEW"
                                            }
                                        ]
                                }
                            ]

                    let rec replace =
                        function
                        | ClaimGrind.Json.JsonValue.Object fields ->
                            fields
                            |> List.map (fun (key, value) ->
                                key,
                                if key = "screen" then
                                    ScreenCodecs.screen.Write supplied
                                else
                                    replace value)
                            |> ClaimGrind.Json.JsonValue.Object
                        | other -> other

                    let custom =
                        ServiceReply.read admitted.Route (replace admitted.Wire)
                        |> CaseBuilders.accepted

                    let customText =
                        ReplyText.resultLines
                            (RenderingContext.forLanguage "en")
                            None
                            (FrameResult.Reply custom)
                        |> String.concat "\n"

                    Expect.stringContains
                        customText
                        "SUPPLIED CLI CONFLICT VIEW"
                        "CLI consumes the supplied Screen without reconstructing business fields."

                    Expect.isFalse
                        (customText.Contains "Change 50")
                        "Typed diagnostic data cannot replace supplied presentation."

                    for language in LocalizationPolicy.languages do
                        let output =
                            DiagnosticText.refusalLinesWithView
                                true
                                (Some(TimelineScreen.rows true entries))
                                (RenderingContext.forLanguage language)
                                (Some "CC-55KW-SSJ4-8HMS-G1BH-73")
                                refusal
                            |> String.concat "\n"

                        Expect.stringContains output "Editor 1" "First supplied author"

                        Expect.stringContains
                            output
                            "Editor 50"
                            "Last supplied author is not dropped"

                        Expect.stringContains output "Change 50" "Last supplied difference"

                        Expect.stringContains
                            output
                            "claimgrind case timeline CC-55KW-SSJ4-8HMS-G1BH-73 --cursor literal-cursor"
                            "Continuation retains the core range cursor"

                        Expect.stringContains
                            output
                            "claimgrind case get CC-55KW-SSJ4-8HMS-G1BH-73"
                            "The next step uses the actual target"

                        for key in [ "label.changesWithheld"; "label.changesErased" ] do
                            Expect.stringContains
                                output
                                (MessageCatalogs.render language key Map.empty)
                                "Disclosure alternatives remain distinct"

                        Expect.isFalse
                            (output.Contains "REVIEW_LATEST" || output.Contains "{\"")
                            "No business tokens or JSON leak into prose")
        ]

[<Tests>]
let hostFailures =
    testCase "host version and installation failures use CLI advice, not browser advice" (fun () ->
        let text language code =
            ReplyText.resultLines
                language
                None
                (FrameResult.HostFailure
                    {
                        Code = code
                        Phase = None
                        Problem = None
                    })
            |> String.concat "\n"

        Expect.stringContains
            (text (RenderingContext.forLanguage "en") HostFailureCode.ContractMismatch)
            "Use the CLI from the same ClaimGrind release as the service."
            "English contract mismatch states the CLI's next step"

        for language in LocalizationPolicy.languages do
            for code, token in
                [
                    HostFailureCode.ContractMismatch, "CONTRACT_MISMATCH"
                    HostFailureCode.InstallationMismatch, "INSTALLATION_MISMATCH"
                ] do
                let rendered = text (RenderingContext.forLanguage language) code

                let browser =
                    ReplyTextFormat.label (RenderingContext.forLanguage language) ("host." + token)

                Expect.isFalse
                    (rendered.Contains browser)
                    $"{language} {token} does not show the browser reload advice"

                Expect.stringContains rendered token $"{language} {token} keeps its code")
