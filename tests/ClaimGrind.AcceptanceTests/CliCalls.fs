module internal ClaimGrind.AcceptanceTests.CliCalls

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

open ClaimGrind.TestSupport

open ClaimGrind.Cli

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open Expecto

let caseSubmission (operation: string) reference revision task values =
    let declaration =
        ClaimGrind.Domain.Tasks.Registry.findDeclaration (TaskId.ofLiteral task)
        |> Option.get

    let expected = Revision.create revision |> Option.get

    let binding =
        if declaration.Creates then
            Binding.CaseNew expected
        else
            Binding.Case(CaseSelector.Reference reference, expected)

    let submission = Submissions.create task (Guid.Parse operation) binding values

    let bytes =
        ClaimGrind.Json.Codec.encode ClaimGrind.Wire.OperationSubmissionCodecs.submission submission

    use document = JsonDocument.Parse bytes
    document.RootElement.Clone()

let frame endpoint input =
    JsonSerializer.Serialize {| endpoint = endpoint; input = input |}
    |> Encoding.UTF8.GetBytes

let preparationCause step kind (reply: JsonElement) =
    Expect.equal
        (reply.GetProperty("delivery").GetString())
        "NOT_SENT"
        "Preparation did not dispatch"

    let preparation = reply.GetProperty("result").GetProperty("preparationFailure")
    Expect.equal (preparation.GetProperty("step").GetString()) step "Preparation step"
    let cause = preparation.GetProperty("cause")
    Expect.equal (cause.GetProperty("kind").GetString()) kind "Preparation cause kind"
    cause

let private deliveryFields exitCode (reply: JsonElement) =
    // Caller consumers require the breaking frame metadata even when values are null.
    reply.GetProperty("endpoint") |> ignore
    reply.GetProperty("operationId") |> ignore
    let delivery = reply.GetProperty("delivery").GetString()
    Expect.contains [ "NOT_SENT"; "DELIVERED"; "UNCERTAIN" ] delivery "Closed delivery state"

    if exitCode = 4 then
        let pending =
            match reply.GetProperty("result").TryGetProperty "outcome" with
            | true, outcome -> outcome.GetProperty("kind").GetString() = "PENDING"
            | _ -> false

        Expect.equal
            delivery
            (if pending then "DELIVERED" else "UNCERTAIN")
            "Pending reads and uncertain submissions remain distinct"

    if exitCode = 0 then
        Expect.equal delivery "DELIVERED" "Success was delivered"

let parse code (result: ProcessRunner.Result) =
    Expect.equal result.ExitCode code "Published CLI exit"

    let admitted =
        ClaimGrind.Cli.Frames.decode result.StandardOutput
        |> Result.defaultWith (fun _ ->
            failtest "Published CLI output is an admitted closed reply frame")

    if code = 4 && admitted.Delivery = ClaimGrind.Cli.DeliveryState.Uncertain then
        let lines =
            UTF8Encoding(false, true).GetString(result.StandardError).TrimEnd('\n').Split('\n')

        let retry = Encoding.UTF8.GetBytes lines[lines.Length - 1]

        Expect.isOk
            (ClaimGrind.Cli.Frames.admit retry)
            "Uncertain delivery retains the exact retry frame"
    elif result.StandardError.Length <> 0 then
        let lines = UTF8Encoding(false, true).GetString(result.StandardError).Split('\n')

        let asked, others =
            lines
            |> Array.partition (fun line ->
                line.StartsWith "This change needs your approval."
                || line.StartsWith "Reading this needs your approval.")

        Expect.isLessThanOrEqual asked.Length 1 "One approval at most for one request"

        if others <> [| "" |] then
            let expected =
                admitted.OperationId
                |> Option.map (fun value -> [| "operation-id " + value.ToString("D"); "" |])

            Expect.equal
                (Some others)
                expected
                "An ID-less call prints the labelled UUID before dispatch"

    Expect.equal (ClaimGrind.Cli.Frames.exitCode admitted) code "Frame and process exits agree"
    use document = JsonDocument.Parse(ReadOnlyMemory result.StandardOutput)
    let reply = document.RootElement.Clone()
    deliveryFields code reply
    reply

let internal invoke
    (fixture: PublishedFixture.Fixture)
    (environment: IReadOnlyDictionary<string, string>)
    arguments
    source
    expected
    =
    let progress =
        match environment.TryGetValue "CLAIMGRIND_CLI_TEST_PROGRESS_FILE" with
        | true, path -> Some path
        | _ -> None

    CliDriverCompletion.run 90_000 Console.Error progress expected (fun () ->
        CliInvocationEvidence.run expected Console.Error progress (fun () ->
            CliSignInProgress.watched progress (fun lost ->
                ProcessRunner.dotnetUnlessAbandoned
                    lost
                    90_000
                    fixture.Cli
                    arguments
                    environment
                    (Some source))))

let run (fixture: PublishedFixture.Fixture) environment source code =
    invoke fixture environment [ "call" ] source code |> parse code

let verb fixture environment arguments code =
    invoke fixture environment (arguments @ [ "--format"; "json" ]) Array.empty code
    |> parse code

let automation fixture endpoint input code =
    run fixture fixture.Environment (frame endpoint input) code

// Resolve before the CLI isolates XDG state: version-manager shims may store their trust there.
let private nodeExecutable =
    lazy
        (let result =
            PublishedProcesses.run
                10000
                (PublishedProcesses.start
                    "node"
                    [ "-p"; "process.execPath" ]
                    (Dictionary<string, string>()))
                None

         Expect.equal
             result.ExitCode
             0
             "Resolve the configured Node runtime before isolated CLI launch"

         let path = UTF8Encoding(false, true).GetString(result.StandardOutput).Trim()

         Expect.isTrue
             (Path.IsPathFullyQualified path && File.Exists path)
             "Node runtime is an executable path"

         path)

let interactiveEnvironment (fixture: PublishedFixture.Fixture) username mode =
    let values = Dictionary<string, string>(fixture.Environment)
    values.Remove("CLAIMGRIND_OIDC_CLIENT_SECRET_FILE") |> ignore
    values["CLAIMGRIND_CLI_AUTH_MODE"] <- "interactive"
    values["CLAIMGRIND_OIDC_CLIENT_ID"] <- "cli"
    values["CLAIMGRIND_OIDC_APPROVAL_CLIENT_ID"] <- "cli-approval"
    values["CLAIMGRIND_CLI_TEST_AUTH_MODE"] <- mode

    values["CLAIMGRIND_CLI_TEST_PROGRESS_FILE"] <-
        Path.Combine(
            fixture.Directory,
            "cli-auth-" + mode + "-" + Guid.NewGuid().ToString("N") + ".progress"
        )

    values["CLAIMGRIND_CLI_TEST_USERNAME"] <- username

    values["CLAIMGRIND_CLI_TEST_CREDENTIALS_FILE"] <-
        Path.Combine(fixture.Directory, "credentials.json")

    values["CLAIMGRIND_CLI_TEST_ISSUER"] <- fixture.Issuer
    values["CLAIMGRIND_CLI_TEST_PUBLIC_CLIENT_ID"] <- "cli"
    values["CLAIMGRIND_CLI_TEST_APPROVAL_CLIENT_ID"] <- "cli-approval"
    values["CLAIMGRIND_CLI_TEST_NODE"] <- nodeExecutable.Value

    values["CLAIMGRIND_CLI_TEST_DRIVER"] <-
        Path.Combine(fixture.Root, "web/e2e/cli-pkce-driver.mjs")

    let launcher =
        FixtureFiles.text
            fixture.Directory
            (if OperatingSystem.IsMacOS() then "open" else "xdg-open")
            // An approval opens a second browser, which leaves its own evidence.
            "#!/bin/sh\ncase \"$1\" in *client_id=cli-approval*) CLAIMGRIND_CLI_TEST_PROGRESS_FILE=\"$CLAIMGRIND_CLI_TEST_PROGRESS_FILE.approval\" ;; esac\nrm -f \"$CLAIMGRIND_CLI_TEST_PROGRESS_FILE.closed\"\nprintf 'launcher-started\\n' > \"$CLAIMGRIND_CLI_TEST_PROGRESS_FILE\"\nexec \"$CLAIMGRIND_CLI_TEST_NODE\" \"$CLAIMGRIND_CLI_TEST_DRIVER\" \"$@\" > \"$CLAIMGRIND_CLI_TEST_PROGRESS_FILE.stdout\" 2> \"$CLAIMGRIND_CLI_TEST_PROGRESS_FILE.stderr\"\n"

    File.SetUnixFileMode(
        launcher,
        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
    )

    values["PATH"] <-
        fixture.Directory
        + string Path.PathSeparator
        + Environment.GetEnvironmentVariable("PATH")

    values

let human fixture username endpoint input code =
    run fixture (interactiveEnvironment fixture username "valid") (frame endpoint input) code

let outcomeKind (reply: JsonElement) =
    reply.GetProperty("result").GetProperty("outcome").GetProperty("kind").GetString()

let data (reply: JsonElement) =
    let outcome = reply.GetProperty("result").GetProperty("outcome")

    let memberName =
        match outcome.GetProperty("kind").GetString() with
        | "REJECTED" -> "rejection"
        | "FAILED" -> "fault"
        | _ -> "data"

    outcome.GetProperty memberName

let require expected reply =
    Expect.equal (outcomeKind reply) expected "Published outcome"
    data reply

let id () = Guid.CreateVersion7().ToString("D")

let lookupReceipt fixture operationId =
    automation fixture "operation.get" {| operationId = operationId |} 0
    |> require "ACCEPTED"
    |> fun value -> value.GetProperty "receipt"

let principal (fixture: PublishedFixture.Fixture) kind subject =
    {|
        kind = kind
        issuer = fixture.Issuer
        subject = subject
    |}

let selectedActorId
    fixture
    (target:
        {|
            kind: string
            issuer: string
            subject: string
        |})
    =
    let rec find cursor =
        let page =
            match cursor with
            | None ->
                human fixture "synthetic-owner" "people.list" {| limit = 50 |} 0
                |> require "SUCCEEDED"
            | Some cursor ->
                human fixture "synthetic-owner" "people.list" {| limit = 50; cursor = cursor |} 0
                |> require "SUCCEEDED"

        let actor =
            page.GetProperty("items").EnumerateArray()
            |> Seq.tryFind (fun item ->
                let principal = item.GetProperty("principal")

                principal.GetProperty("kind").GetString() = target.kind
                && principal.GetProperty("issuer").GetString() = target.issuer
                && principal.GetProperty("subject").GetString() = target.subject)

        match actor with
        | Some actor -> actor.GetProperty("actor").GetProperty("actorId").GetString() |> nonNull
        | None ->
            match page.GetProperty("nextCursor").GetString() with
            | null -> failtest "Synthetic target must be registered before actor selection."
            | cursor -> find (Some cursor)

    find None

let installationGrantInputs role =
    dict [ "input:role", box role; "input:scope", box {| kind = "INSTALLATION" |} ]

let caseGrantInputs role reference =
    dict
        [
            "input:role", box role
            "input:scope",
            box
                {|
                    kind = "CASE"
                    target =
                        {|
                            kind = "REFERENCE"
                            caseReference = reference
                        |}
                |}
        ]

let reviewedActorRevision fixture actorId =
    human fixture "synthetic-owner" "people.grants" {| actorId = actorId; limit = 1 |} 0
    |> require "SUCCEEDED"
    |> fun value -> value.GetProperty("revision").GetInt64()

let setGrant fixture target role active =
    let actorId = selectedActorId fixture target
    let revision = reviewedActorRevision fixture actorId

    let source =
        frame
            "operation.execute"
            {|
                operationId = id ()
                task = (if active then "people.grant" else "people.revoke")
                binding =
                    {|
                        kind = "PEOPLE"
                        actorId = actorId
                        expectedRevision = revision
                    |}
                inputs = installationGrantInputs role
            |}

    run fixture (interactiveEnvironment fixture "synthetic-owner" "valid") source 0
    |> require "ACCEPTED"
    |> ignore

let grant fixture target role = setGrant fixture target role true

/// The people that the published checks act as, each admitted with every role at once.
let private admissions (fixture: PublishedFixture.Fixture) =
    [
        "SERVICE", "service", "Published service", [ "CASE_HANDLER"; "PAYMENT_RECORDER" ]
        "HUMAN", IdentityRealm.stewardSubject, "Published steward", [ "DATA_STEWARD" ]
        "HUMAN", IdentityRealm.readerSubject, "Published reader", [ "CASE_READER" ]
        "HUMAN",
        IdentityRealm.editorSubject,
        "Published editor",
        [ "CASE_HANDLER"; "PAYMENT_RECORDER" ]
    ]
    |> List.map (fun (kind, subject, displayName, roles) ->
        frame
            "operation.execute"
            {|
                operationId = id ()
                task = "people.admit"
                binding =
                    {|
                        kind = "PEOPLE"
                        expectedRevision = 0L
                    |}
                inputs =
                    dict
                        [
                            "input:principal.kind", box kind
                            "input:principal.issuer", box fixture.Issuer
                            "input:principal.subject", box subject
                            "input:profile.displayName", box displayName
                            "input:grants", box (roles |> List.map installationGrantInputs)
                        ]
            |})

let setup fixture =
    // The published owner credential must postdate bootstrap publication by more
    // than the allowed clock lead. The issuer stamps it in whole seconds.
    System.Threading.Thread.Sleep(TimeSpan.FromSeconds 3.)

    // The owner approves each admission, which a batch cannot ask for.
    for admission in admissions fixture do
        run fixture (interactiveEnvironment fixture "synthetic-owner" "valid") admission 0
        |> require "ACCEPTED"
        |> ignore

    // Automation begins with new service tokens. Let their whole-second issuance
    // exceed the maximum provider clock lead after the fixture's admissions commit.
    System.Threading.Thread.Sleep(TimeSpan.FromSeconds 3.)
