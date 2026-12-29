module ClaimGrind.Tests.CliInvocationTests

open ClaimGrind.Cli
open ClaimGrind.CommandLine

open System
open System.Text
open System.Text.Json.Nodes
open Expecto
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.TestSupport
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification

let private aliases () =
    for command, topic in
        [
            "help", CliTopic.Help HelpTopic.Help
            "version", CliTopic.Help HelpTopic.Version
            "schema", CliTopic.Help HelpTopic.Schema
            "call", CliTopic.Help HelpTopic.Call
            "batch", CliTopic.Help HelpTopic.Batch
        ] do
        for alias in [ "--help"; "-h" ] do
            Expect.equal
                (CliInvocations.admit [ command; alias ])
                (Ok(CliInvocation.Help(topic, (RenderingContext.forLanguage "en"), false)))
                "Offline exact aliases"

            Expect.equal
                (CliInvocations.admit [ command; alias; "--language"; "lv" ])
                (Ok(CliInvocation.Help(topic, RenderingContext.forLanguage "lv", false)))
                "Global rendering options apply to help aliases"

            Expect.isError
                (CliInvocations.admit [ command; alias; "unexpected" ])
                "Extra operands never dispatch"

    for language in LocalizationPolicy.languages do
        for topic in CliTopic.all do
            Expect.equal
                (CliInvocations.admit [ "help"; CliTopic.token topic; "--language"; language ])
                (Ok(CliInvocation.Help(topic, (RenderingContext.forLanguage language), false)))
                "Canonical localized help"

            Expect.isGreaterThan
                (ClaimGrind.Cli.ContractDiscovery.helpTopic
                    (RenderingContext.forLanguage language)
                    topic)
                    .Length
                20
                "Useful guidance"

let private options () =
    Expect.equal
        (CliInvocations.admit [ "batch" ])
        (Ok(CliInvocation.Batch CliPresentationOptions.empty))
        "Batch admits structured requests"

    Expect.equal
        (CliInvocations.admit [ "help"; "session" ])
        (Ok(CliInvocation.CommandHelp([ "session" ], RenderingContext.forLanguage "en", false)))
        "Session help belongs to browser-session management"

    Expect.equal
        (CliInvocations.admit [ "session" ])
        (Ok(CliInvocation.CommandHelp([ "session" ], RenderingContext.forLanguage "en", false)))
        "The former batch command does not read standard input"

    Expect.equal
        (CliInvocations.admit [ "call" ])
        (Ok(CliInvocation.Call CliPresentationOptions.empty))
        "An ordinary call starts a fresh attempt."

    for args in
        [
            [ "call"; "--format"; "text" ]
            [ "help"; "--language"; "unknown" ]
            [ "help"; "call"; "--language"; "en"; "--language"; "en" ]
            [ "help"; "secret-canary" ]
            [ "help"; "secret-canary" ]
            [ "help"; "summary"; "extra" ]
            [ "help"; "acts"; "case.open"; "extra" ]
            [ "schema"; "context"; "extra" ]
            [ "help"; "--format"; "text"; "--format"; "text" ]
        ] do
        Expect.isError (CliInvocations.admit args) "Unsupported combinations refuse atomically"

    Expect.equal
        (CliInvocations.admit [ "help"; "case"; "open"; "--format"; "text"; "--language"; "ar" ])
        (Ok(
            CliInvocation.CommandHelp(
                [ "case"; "open" ],
                (RenderingContext.forLanguage "ar"),
                false
            )
        ))
        "Explicit human format"

    Expect.isOk
        (Frames.admit (Encoding.UTF8.GetBytes "{\"endpoint\":\"context\",\"input\":{}}"))
        "Help example is admitted"

let private descriptionPunctuation () =
    for language in LocalizationPolicy.languages do
        let rendering = RenderingContext.forLanguage language

        let overview =
            ContractDiscovery.helpTopic rendering (CliTopic.Help HelpTopic.Overview)

        let familyHelp =
            CommandGrammar.families
            |> List.choose (fun family -> Discovery.commandHelp rendering [ family ])

        let descriptions =
            overview :: familyHelp
            |> List.collect (fun text -> text.Split('\n') |> Array.toList)
            |> List.filter (fun line ->
                line.Contains(" — ", StringComparison.Ordinal)
                && not (line.TrimStart().StartsWith "--"))

        Expect.isNonEmpty descriptions "Help exposes family and verb descriptions"

        for description in descriptions do
            Expect.isFalse
                (description.EndsWith('.')
                 || description.EndsWith('。')
                 || description.EndsWith('۔'))
                "Description lines omit final full stops"

[<Tests>]
let tests =
    testList
        "CLI invocation admission"
        [
            testCase "exact help aliases and all localized topics" aliases
            testCase "strict human versus machine option combinations" options
            testCase "rendering options are global before the terminator" (fun () ->
                let rendering = RenderingContext.create "lv" "de-DE" |> Option.get

                let overview =
                    Ok(CliInvocation.Help(CliTopic.Help HelpTopic.Overview, rendering, false))

                Expect.equal
                    (CliInvocations.admit [ "--language"; "lv"; "--display-locale=de-DE"; "help" ])
                    overview
                    "Leading rendering options reach the help renderer"

                Expect.equal
                    (CliInvocations.admit [ "help"; "--language=lv"; "--display-locale"; "de-DE" ])
                    overview
                    "Trailing rendering options reach the same renderer"

                Expect.equal
                    (CliInvocations.admit [ "version"; "--language"; "ja" ])
                    (Ok(CliInvocation.Version false))
                    "Version accepts a valid global option"

                Expect.equal
                    (CliInvocations.admit [ "--display-locale"; "de-DE"; "schema"; "invocation" ])
                    (Ok(CliInvocation.Schema(CliSchema.Named "invocation")))
                    "Offline discovery also accepts leading globals"

                for words, invocation in
                    [
                        [ "call" ],
                        CliInvocation.Call
                            {
                                Language = Some "lv"
                                DisplayLocale = Some "de-DE"
                            }
                        [ "batch" ],
                        CliInvocation.Batch
                            {
                                Language = Some "lv"
                                DisplayLocale = Some "de-DE"
                            }
                        [ "shell" ],
                        CliInvocation.Shell
                            {
                                Language = Some "lv"
                                DisplayLocale = Some "de-DE"
                            }
                        [ "configure"; "--show" ],
                        CliInvocation.Configure(
                            ConfigureAction.Show,
                            false,
                            {
                                Language = Some "lv"
                                DisplayLocale = Some "de-DE"
                            }
                        )
                        [ "recovery"; "list" ],
                        CliInvocation.Recovery
                            {
                                Action = RecoveryAction.List
                                Text = true
                                Rendering = rendering
                            }
                    ] do
                    let flags = [ "--language"; "lv"; "--display-locale"; "de-DE" ]

                    Expect.equal
                        (CliInvocations.admit (flags @ words))
                        (Ok invocation)
                        "Leading globals"

                    Expect.equal
                        (CliInvocations.admit (words @ flags))
                        (Ok invocation)
                        "Trailing globals"

                let after = [ "case"; "get"; "--"; "--language" ]

                Expect.equal
                    (CliInvocations.admit after)
                    (Ok(CliInvocation.Verb after))
                    "The terminator preserves operands"

                Expect.equal
                    (CliInvocations.admit [ "--language=lv"; "version"; "--language=ja" ])
                    (Error(UsageError.DuplicateOption "--language"))
                    "A duplicate across the command stands refused")
            testCase
                "family and verb descriptions have no trailing full stop"
                descriptionPunctuation
        ]

let private prepared arguments =
    Grammar.prepare (fun () -> "10000000-0000-7000-8000-000000000001") arguments
    |> Result.defaultWith (fun issues -> failtestf "Request preparation failed: %A" issues)

let private verbPreparation () =
    let args =
        [
            "case"
            "close"
            "--outcome"
            "other"
            "CC-DZXV-W4P3-TR4W-QN99-83"
            "--expected-revision"
            "1"
        ]

    let actual =
        Grammar.prepareOffline (args @ [ "--dry-run" ])
        |> Result.defaultWith (fun errors -> failtestf "Offline preparation: %A" errors)
        |> Option.defaultWith (fun () -> failtest "An offline operation draft is required")

    Expect.equal actual.Format VerbFormat.Text "Human acts default to text"

    let execution =
        Frames.admit actual.Bytes
        |> Result.defaultWith (fun _ -> failtest "Explicit raw-frame admission")

    Expect.isTrue
        (Frames.isProvisional execution)
        "Explicit submission acquires a provisional identity"

    Expect.isTrue
        (Frames.reportsIdentity execution)
        "The allocated identity is reported to the caller"

    let raw =
        StrictJson.read ClaimGrind.Cli.FrameReader.MaximumBytes actual.Bytes
        |> Result.defaultWith (fun error -> failtestf "Draft JSON: %A" error)

    let input = JsonValue.tryMember "input" raw |> Option.get
    Expect.isNone (JsonValue.tryMember "operationId" input) "Offline drafting allocates no identity"

    Expect.equal
        (JsonValue.tryMember "binding" input
         |> Option.bind (JsonValue.tryMember "target"))
        (Some(
            JsonValue.Object
                [
                    "kind", JsonValue.String "REFERENCE"
                    "caseReference", JsonValue.String "CC-DZXV-W4P3-TR4W-QN99-83"
                ]
        ))
        "Authored target is retained"

    Expect.equal
        (JsonValue.tryMember "binding" input
         |> Option.bind (JsonValue.tryMember "expectedRevision"))
        (Some(JsonValue.Integer 1L))
        "Authored revision remains exact"

    Expect.equal
        (JsonValue.tryMember "task" input)
        (Some(JsonValue.String "case.close"))
        "Authored act remains exact"

    let preview =
        prepared (args @ [ "--preview"; "--format"; "json"; "--language"; "lv" ])

    Expect.equal preview.Format VerbFormat.Json "Explicit JSON format"
    Expect.equal preview.Language "lv" "Explicit language"

    Expect.equal
        (Frames.admit preview.Bytes |> Result.map (Frames.endpoint >> Api.id))
        (Ok "operation.preview")
        "Preview uses shared preview endpoint"

    for rejected in
        [
            [ "case"; "close"; "--outcome"; "other"; "CC-DZXV-W4P3-TR4W-QN99-83" ]
            args @ [ "--expected-revision"; "2" ]
            args @ [ "--unknown"; "x" ]
            args @ [ "extra" ]
            args @ [ "--format"; "binary" ]
        ] do
        Expect.isError
            (Grammar.prepare (fun () -> Guid.NewGuid().ToString("D")) rejected)
            "Malformed verbs refuse atomically"

let private offlineIssues arguments =
    let draft =
        Grammar.prepareOffline (arguments @ [ "--dry-run" ])
        |> Result.defaultWith (fun error -> failtestf "Offline admission: %A" error)
        |> Option.defaultWith (fun () -> failtest "An offline draft is required")

    Expect.isEmpty draft.Bytes "A field refusal emits no request bytes"

    draft.Issues
    |> Option.defaultWith (fun () -> failtest "Expected a field refusal")
    |> InputIssues.toList
    |> List.map (fun issue -> issue.Target, issue.Violation)

let private globalOptionsAndHelp () =
    let reference = "CC-DZXV-W4P3-TR4W-QN99-83"

    for options in
        [
            [ "--format"; "json" ]
            [ "--language=de" ]
            [ "--display-locale"; "de-DE" ]
            [ "--details" ]
            [ "--actions" ]
            [ "--dry-run" ]
        ] do
        let command = [ "case"; "get"; reference ]
        let leading = prepared (options @ command)
        let trailing = prepared (command @ options)
        Expect.equal leading.Bytes trailing.Bytes "Global option position preserves the request"

        Expect.equal
            leading.Rendering
            trailing.Rendering
            "Global option position preserves rendering"

        Expect.equal leading.Details trailing.Details "Details apply on either side"
        Expect.equal leading.DryRun trailing.DryRun "Dry run applies on either side"
        Expect.equal leading.Format trailing.Format "Format applies on either side"

    for arguments in
        [
            [ "case"; "get"; reference; "--help" ]
            [ "case"; "get"; reference; "-h" ]
            [ "case"; "get"; "-h"; reference ]
            [ "case"; "-h"; "get"; reference ]
        ] do
        Expect.equal
            (CliInvocations.admit arguments)
            (Ok(
                CliInvocation.CommandHelp(
                    [ "case"; "get" ],
                    RenderingContext.forLanguage "en",
                    false
                )
            ))
            "An operand is not part of the command help path"

    for source, text in [ [ "--text"; "-h" ], "-h"; [ "--text=--urgent" ], "--urgent" ] do
        let arguments = [ "note"; "add"; reference ] @ source @ [ "--dry-run" ]

        Expect.equal
            (CliInvocations.admit arguments)
            (Ok(CliInvocation.Verb arguments))
            "Text stays literal"

        let draft = Grammar.prepareOffline arguments |> CaseBuilders.accepted |> Option.get
        let json = StrictJson.read 4096 draft.Bytes |> CaseBuilders.accepted

        let value =
            JsonValue.tryMember "input" json |> Option.bind (JsonValue.tryMember "inputs")

        Expect.equal
            (value |> Option.bind (JsonValue.tryMember "input:noteText"))
            (Some(JsonValue.String text))
            "The authored string survives argument classification"

    let terminated = [ "case"; "get"; "--"; "-h" ]

    Expect.equal
        (CliInvocations.admit terminated)
        (Ok(CliInvocation.Verb terminated))
        "The sentinel stops help detection"

[<Tests>]
let grammarTests =
    testList
        "derived CLI verbs"
        [
            testCase "preparation is exact and malformed flags fail" verbPreparation
            testCase
                "global option position and unconsumed help are independent"
                globalOptionsAndHelp
            testCase "offline notes enforce current scalar admission" (fun () ->
                for text, expected in
                    [
                        "a\rb", Violation.ControlCharacters
                        "a\u202Eb", Violation.FormattingCharacter
                        String.replicate 2001 "💧", Violation.TooLong 2000
                    ] do
                    Expect.equal
                        (offlineIssues
                            [ "note"; "add"; "CC-DZXV-W4P3-TR4W-QN99-83"; "--text"; text ])
                        [ InputTarget.NoteText, expected ]
                        "The field issue retains the specific scalar rule")
            testCase "offline amount pairing reports a field issue" (fun () ->
                Expect.equal
                    (offlineIssues [ "case"; "open"; "--claimed-amount"; "10" ])
                    [
                        InputTarget.Field BusinessField.ClaimedCurrency,
                        Violation.AmountCurrencyPairRequired
                    ]
                    "Grammar admits the option and the domain checks the pair")
        ]

let private nonLedgerVerbExamples =
    CommandGrammar.operations
    |> List.filter (fun operation -> (TaskRouting.act operation).IsNone)
    |> List.map (fun operation ->
        ClaimGrind.Tests.CliExamples.queryArguments operation,
        ActorEndpoint.token (TaskRouting.endpoint operation))

let private assertNonLedgerVerbCoverage registry mapped =
    // Session and approval routes are browser transport; preview is selected by an act option. Retired human history/activity verbs remain explicit API calls.
    let excluded =
        Set.ofList [ "session"; "session.logout"; "approval.start"; "operation.preview" ]

    let eligible =
        registry
        |> List.filter (fun endpoint ->
            not (Api.executesLedger endpoint)
            && not (Set.contains (Api.id endpoint) excluded))
        |> List.map Api.id
        |> Set.ofList

    Expect.equal
        (List.distinct mapped).Length
        mapped.Length
        "Each eligible read or operational write has exactly one verb mapping"

    Expect.equal
        (Set.ofList mapped)
        eligible
        "Verb mappings exactly cover eligible reads and operational writes"

let private nonLedgerVerbs () =
    let mapped =
        nonLedgerVerbExamples
        |> List.map (fun (arguments, endpoint) ->
            let invocation = prepared arguments

            let admitted =
                Frames.admit invocation.Bytes
                |> Result.defaultWith (fun _ -> failtest "Prepared read frame")

            let actual = Frames.endpoint admitted |> Api.id
            Expect.equal actual endpoint "A read or operational verb selects its registry endpoint"

            actual)

    assertNonLedgerVerbCoverage Api.all mapped

let private nonLedgerCoverageControls () =
    let mapped = nonLedgerVerbExamples |> List.map snd
    assertNonLedgerVerbCoverage Api.all mapped

    Expect.throws
        (fun () -> assertNonLedgerVerbCoverage Api.all ("synthetic.read" :: mapped))
        "A mapping outside the closed endpoint registry is rejected"

    Expect.throws
        (fun () -> assertNonLedgerVerbCoverage Api.all (List.tail mapped))
        "Removing a required mapping fails the same coverage assertion"

    Expect.throws
        (fun () -> assertNonLedgerVerbCoverage Api.all (List.head mapped :: mapped))
        "Duplicating a mapping fails uniqueness even when sets agree"

let private lookupVerb () =
    let operationId = "10000000-0000-7000-8000-000000000003"
    let invocation = prepared [ "operation"; "get"; operationId ]

    let admitted =
        Frames.admit invocation.Bytes
        |> Result.defaultWith (fun _ -> failtest "Lookup frame")

    Expect.equal
        (Api.id (Frames.endpoint admitted))
        Api.operationGet.Token
        "Registry-selected lookup"

    Expect.equal
        (Api.effect (Frames.endpoint admitted))
        EndpointEffect.Read
        "Lookup reads without appending"

    Expect.equal
        (Frames.input admitted)
        (Api.operationGet.Input.Write { OperationId = Guid.Parse operationId })
        "Caller supplies operation ID only"

let private localizedReplyRendering () =
    for endpoint in Api.all do
        let samples = ClaimGrind.TestSupport.ResponseExamples.samples endpoint.Token

        for encoded in
            samples
            |> List.filter (fun bytes ->
                let value =
                    StrictJson.read Limits.MaximumResponseBytes bytes
                    |> Result.defaultWith (string >> failtest)

                JsonValue.tryMember "representation" value <> Some(JsonValue.String "DATA")) do
            let reply =
                StrictJson.read Limits.MaximumResponseBytes encoded
                |> Result.defaultWith (string >> failtest)

            let operation = JsonValue.tryMember "operationId" reply

            let frame =
                {
                    Endpoint = Some endpoint.Id
                    OperationId =
                        operation
                        |> Option.map (fun value ->
                            Codec.uuid.Read "$.operationId" value
                            |> Result.defaultWith (string >> failtest))
                    Delivery = DeliveryState.Delivered
                    Result =
                        FrameResult.Reply(
                            ServiceReply.read endpoint reply
                            |> Result.defaultWith (fun _ -> failtest "Frozen DTO")
                        )
                }

            let expected =
                JsonValue.Object
                    [
                        "endpoint", JsonValue.String(EndpointIds.token frame.Endpoint.Value)
                        "operationId", defaultArg operation JsonValue.Null
                        "delivery", JsonValue.String "DELIVERED"
                        "result", reply
                    ]
                |> WireWriter.bytes

            Expect.equal
                (Frames.encode frame)
                expected
                "Typed frames preserve the provided JSON member order and bytes"

            for language in LocalizationPolicy.languages do
                let rendered =
                    ClaimGrind.Cli.ReplyText.bytes (RenderingContext.forLanguage language) frame
                    |> Encoding.UTF8.GetString

                Expect.isTrue
                    (rendered.EndsWith("\n", StringComparison.Ordinal))
                    "Human output ends with LF"

                Expect.isGreaterThan rendered.Length 1 "Every admitted reply has human output"

                Expect.isFalse
                    (rendered.Contains "{\"" || rendered.Contains "[{\"")
                    "Human replies never fall back to serialized business objects"

                Expect.isFalse
                    (System.Text.RegularExpressions.Regex.IsMatch(
                        rendered,
                        @"(?:^|\s|:)(?:label|field|act|role|capability|view|headline|caseStage|requesterState|accountState|cli)\.[A-Za-z0-9_.]+"
                    ))
                    "Every human descriptor uses translated labels and sentences"

[<Tests>]
let renderingTests =
    testList
        "CLI verb rendering"
        [
            testCase "every read and operational write has a registry-selected verb" nonLedgerVerbs
            testCase
                "operation resolution keeps explicit identifiers and prior uncertainty"
                lookupVerb
            testCase
                "non-ledger coverage rejects added endpoints and missing or repeated mappings"
                nonLedgerCoverageControls
            testCase "frozen admitted replies render in every language" localizedReplyRendering
        ]

let private peoplePreviewInvocation verb =
    let role =
        if List.contains verb [ "grant"; "revoke" ] then
            [ "--role"; "CASE_READER"; "--installation" ]
        else
            []

    let prepared =
        prepared (
            ([ "people"; verb ]
             @ (if verb = "register" then
                    [
                        "--principal-kind"
                        "HUMAN"
                        "--issuer"
                        "https://issuer.example/"
                        "--subject"
                        "synthetic-subject"
                    ]
                else
                    [ "10000000-0000-7000-8000-000000000001"; "--expected-revision"; "1" ])
             @ [ "--preview" ])
            @ role
            @ (if verb = "register" then [ "--name"; "Authored" ] else [])
        )

    Frames.admit prepared.Bytes |> Result.defaultWith (fun _ -> failtest "Prepared")


let private peoplePreviewFrame
    (input: OperationSubmission)
    enabledBefore
    enabledAfter
    grantBefore
    grantAfter
    =
    let registering = input.Task = TaskId.ofLiteral "people.register"

    let principal =
        if registering then
            let text target =
                input.Envelope.Inputs[TaskInputId.Target target]
                |> function
                    | SubmissionValue.Text text -> text
                    | _ -> failtest "Text expected"

            PrincipalKey.human
                (text InputTarget.PrincipalIssuer)
                (text InputTarget.PrincipalSubject)
            |> CaseBuilders.accepted
        else
            PrincipalKey.human "https://issuer.example/" "synthetic"
            |> CaseBuilders.accepted

    let profile =
        ActorProfile.parse
            {
                DisplayName = if registering then "Authored" else "Synthetic account"
                DigestEmail = None
                Contact = None
            }
        |> CaseBuilders.accepted

    let target =
        if registering then
            None
        else
            Some(
                DomainInputs.namedActorReference
                    (CliReplyFixtures.receipt.RecordedBy |> AuthorityRef.actor |> Option.get)
                        .ActorId
                    "Synthetic account"
            )

    let change before after =
        if before = after then
            None
        else
            Some
                {
                    ValueChange.Before = before
                    After = after
                }

    let description =
        {
            PersonPartDescription.Profiles =
                {
                    Before = if registering then None else Some profile
                    After = Some profile
                }
            Principal =
                if registering then
                    Some
                        {
                            Before = None
                            After = Some principal
                        }
                else
                    None
            Enabled = change (Some enabledBefore) (Some enabledAfter)
            ProfilePresent = change (Some(not registering)) (Some true)
            DisplayName =
                if registering then
                    Some
                        {
                            ValueChange.Before = None
                            After = Some profile.DisplayName
                        }
                else
                    None
            DigestEmail = None
            Contact = None
            Grants =
                if grantBefore <> grantAfter then
                    [
                        {
                            Grant =
                                {
                                    Role = Role.CaseReader
                                    Scope = Scope.Installation
                                }
                            Before = grantBefore
                            After = grantAfter
                        }
                    ]
                else
                    []
        }

    let id =
        match (Submissions.command input).Binding with
        | Binding.People(id, _) -> ActorId.value id
        | _ -> input.OperationId

    let review =
        {
            OperationReview.ChangesOwnSignInIdentity = false
            PaymentPayees = []
            ReviewFacts = []
            PaymentCurrencyMismatch = None
            AttachmentNameChange = None
            PeopleAccess = None
            Task = input.Task
            Binding = (Submissions.command input).Binding
            Opening = None
            Target = ReviewTarget.Person target
            References =
                {
                    Actors = target |> Option.toList
                    Cases = []
                }
            Context =
                {
                    ProductVersion = "fixture"
                    Basis = DomainInputs.workBasis
                }
            Changes =
                [
                    {
                        PartId = id
                        Revision =
                            if registering then
                                Revision.first
                            else
                                Revision.create 2L |> Option.get
                        Description = PartDescription.Person description
                    }
                ]
        }

    let response =
        {
            PreviewReply.OperationId = input.OperationId
            Outcome = Outcome.Succeeded(Previewed.Reviewed review)
        }

    let frame =
        {
            Endpoint = Some(EndpointId.Actor(ActorEndpoint.Operation OperationEndpoint.Preview))
            OperationId = Some response.OperationId
            Delivery = DeliveryState.Delivered
            Result = FrameResult.Reply(ClaimGrind.Tests.CliReplies.humanPreview input response)
        }

    frame

let private peoplePreviewText verb enabledBefore enabledAfter grantBefore grantAfter =
    let invocation = peoplePreviewInvocation verb

    let input =
        Frames.value Api.operationPreview invocation
        |> Option.defaultWith (fun () -> failtest "Preview input required")

    let frame =
        peoplePreviewFrame input enabledBefore enabledAfter grantBefore grantAfter

    for language in LocalizationPolicy.languages do
        let rendered =
            ClaimGrind.Cli.ReplyText.bytesFor
                (RenderingContext.forLanguage language)
                (Some invocation)
                frame
            |> Encoding.UTF8.GetString

        let labels, human, reader, installation =
            match language with
            | "en" ->
                [
                    "Register account"
                    "Enable account"
                    "Disable account"
                    "Grant role"
                    "Revoke role"
                ],
                "Person",
                "Case reader",
                "All cases"
            | "lv" ->
                [
                    "Reģistrēt kontu"
                    "Iespējot kontu"
                    "Atspējot kontu"
                    "Piešķirt lomu"
                    "Atsaukt lomu"
                ],
                "Persona",
                "Lietu lasītājs",
                "Visas lietas"
            | "ar" ->
                [ "تسجيل حساب"; "تمكين الحساب"; "تعطيل الحساب"; "منح دور"; "سحب دور" ],
                "شخص",
                "قارئ الملفات",
                "جميع الملفات"
            | "ko" ->
                [ "계정 등록"; "계정 활성화"; "계정 비활성화"; "역할 부여"; "역할 회수" ], "사용자", "청구 건 열람자", "모든 청구 건"
            | "ja" ->
                [ "アカウントを登録"; "アカウントを有効化"; "アカウントを無効化"; "役割を付与"; "役割を取り消す" ],
                "個人",
                "案件閲覧者",
                "すべての案件"
            | "zh-Hans" -> [ "注册账户"; "启用账户"; "停用账户"; "授予角色"; "撤销角色" ], "人员", "案件阅读者", "所有案件"
            | "zh-Hant" -> [ "註冊帳戶"; "啟用帳戶"; "停用帳戶"; "授予角色"; "撤銷角色" ], "人員", "案件讀取者", "所有案件"
            | "es" ->
                [
                    "Registrar una cuenta"
                    "Activar la cuenta"
                    "Desactivar la cuenta"
                    "Asignar un rol"
                    "Revocar un rol"
                ],
                "Persona",
                "Lector de expedientes",
                "Todos los expedientes"
            | "de" ->
                [
                    "Konto registrieren"
                    "Konto aktivieren"
                    "Konto deaktivieren"
                    "Rolle zuweisen"
                    "Rolle entziehen"
                ],
                "Person",
                "Fallleser",
                "Alle Fälle"
            | _ -> failtest "Every supported language needs independently authored labels"

        let act =
            List.zip [ "register"; "enable"; "disable"; "grant"; "revoke" ] labels
            |> Map.ofList
            |> Map.find verb

        Expect.stringContains rendered act "Core review identifies the exact authored action"

        if verb = "register" then
            let details =
                ReplyText.bytesForWithDetails
                    true
                    (RenderingContext.forLanguage language)
                    (Some invocation)
                    frame
                |> Encoding.UTF8.GetString

            for expected in [ human; "https://issuer.example/"; "synthetic-subject" ] do
                Expect.stringContains
                    details
                    expected
                    "Core principal details retain the exact registration target"
        else
            Expect.stringContains
                rendered
                "Synthetic account"
                "Core target caption survives without client reconstruction"

        if verb <> "register" && enabledBefore <> enabledAfter then
            let yes, no =
                match language with
                | "en" -> "Yes", "No"
                | "lv" -> "Jā", "Nē"
                | "ar" -> "نعم", "لا"
                | "ko" -> "예", "아니요"
                | "ja" -> "はい", "いいえ"
                | "zh-Hans"
                | "zh-Hant" -> "是", "否"
                | "es" -> "Sí", "No"
                | "de" -> "Ja", "Nein"
                | _ -> failtest "Every supported language needs independent boolean labels"

            let expected =
                (if enabledBefore then yes else no) + " → " + (if enabledAfter then yes else no)

            Expect.stringContains rendered expected "The enabled transition is displayed"

        if grantBefore <> grantAfter then
            let absent = MessageCatalogs.render language "label.notRecorded" Map.empty

            let expected role =
                if grantBefore then
                    role + " → " + absent
                else
                    absent + " → " + role

            Expect.stringContains rendered reader "The stable assignment identifies the role"

            Expect.stringContains
                rendered
                (expected installation)
                "The scope is displayed in the correct direction"

[<Tests>]
let peopleTextTests =
    testList
        "CLI people preview text"
        [
            testCase "register" (fun () -> peoplePreviewText "register" false true false false)
            testCase "enable" (fun () -> peoplePreviewText "enable" false true false false)
            testCase "disable" (fun () -> peoplePreviewText "disable" true false false false)
            testCase "grant" (fun () -> peoplePreviewText "grant" true true false true)
            testCase "revoke" (fun () -> peoplePreviewText "revoke" true true true false)
        ]

[<Tests>]
let recoveryCommands =
    testList
        "CLI unconfirmed changes"
        [
            testCase
                "an invalid explicit execute ID cannot become an unconfirmed journal entry"
                (fun () ->
                    let input =
                        Frames.input
                            (prepared
                                [
                                    "case"
                                    "close"
                                    "--outcome"
                                    "other"
                                    "CC-DZXV-W4P3-TR4W-QN99-83"
                                    "--expected-revision"
                                    "1"
                                ])
                                .Invocation

                    let fields =
                        match input with
                        | JsonValue.Object fields -> fields
                        | _ -> failtest "Object input"

                    let frame fields =
                        JsonValue.Object
                            [
                                "endpoint", JsonValue.String "operation.execute"
                                "input", JsonValue.Object fields
                            ]
                        |> WireWriter.bytes

                    let missing =
                        fields
                        |> List.filter (fst >> ((<>) "operationId"))
                        |> frame
                        |> Frames.admit

                    Expect.isOk missing "The CLI fills omitted execute identity"

                    let invalid =
                        fields
                        |> List.map (fun (key, value) ->
                            key,
                            if key = "operationId" then
                                Codec.uuid.Write(
                                    Guid.Parse "10000000-0000-4000-8000-000000000001"
                                )
                            else
                                value)
                        |> frame
                        |> Frames.admit

                    Expect.isError invalid "UUIDv4 cannot be journaled or dispatched as a change")
            testCase "list and check admit explicit scope-independent attempt identity" (fun () ->
                let attempt = System.Guid.Parse "10000000-0000-7000-8000-000000000003"

                for arguments, action in
                    [
                        [ "recovery"; "list" ], RecoveryAction.List
                        [ "recovery"; "check"; string attempt ],
                        RecoveryAction.Attempt(RecoveryAttemptAction.Check, attempt)
                    ] do
                    match CliInvocations.admit arguments with
                    | Ok(CliInvocation.Recovery request) ->
                        Expect.equal request.Action action "Command meaning"
                    | _ -> failtest "Expected a recovery command"

                for verb in [ "settle"; "resolve" ] do
                    Expect.isError
                        (CliInvocations.admit [ "recovery"; verb; string attempt ])
                        "Removed verbs have no aliases"

                let lookup = prepared [ "operation"; "get"; string attempt ]

                Expect.equal
                    (Frames.endpoint lookup.Invocation).Id
                    Api.operationGet.Id
                    "Current lookup endpoint"

                Expect.equal
                    (Api.effect (Frames.endpoint lookup.Invocation))
                    EndpointEffect.Read
                    "Lookup appends nothing"

                Expect.isTrue
                    (Api.requiresInstallation (Frames.endpoint lookup.Invocation))
                    "Lookup remains installation bound")
        ]
