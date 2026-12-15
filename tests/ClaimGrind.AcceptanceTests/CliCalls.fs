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
        let actual = UTF8Encoding(false, true).GetString(result.StandardError)

        let expected =
            admitted.OperationId
            |> Option.map (fun value -> "operation-id " + value.ToString("D") + "\n")

        Expect.equal
            (Some actual)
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
            ProcessRunner.dotnet 90_000 fixture.Cli arguments environment (Some source)))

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
    values["CLAIMGRIND_CLI_TEST_NODE"] <- nodeExecutable.Value

    values["CLAIMGRIND_CLI_TEST_DRIVER"] <-
        Path.Combine(fixture.Root, "web/e2e/cli-pkce-driver.mjs")

    let launcher =
        FixtureFiles.text
            fixture.Directory
            (if OperatingSystem.IsMacOS() then "open" else "xdg-open")
            "#!/bin/sh\nprintf 'launcher-started\\n' > \"$CLAIMGRIND_CLI_TEST_PROGRESS_FILE\"\nexec \"$CLAIMGRIND_CLI_TEST_NODE\" \"$CLAIMGRIND_CLI_TEST_DRIVER\" \"$@\" > \"$CLAIMGRIND_CLI_TEST_PROGRESS_FILE.stdout\" 2> \"$CLAIMGRIND_CLI_TEST_PROGRESS_FILE.stderr\"\n"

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

let private grantFrame actorId revision role =
    frame
        "operation.execute"
        {|
            operationId = id ()
            task = "people.grant"
            binding =
                {|
                    kind = "PEOPLE"
                    actorId = actorId
                    expectedRevision = revision
                |}
            inputs = installationGrantInputs role
        |}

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

let private setupFrames (fixture: PublishedFixture.Fixture) =
    let registrations =
        [
            "SERVICE", "service", "Published service", [ "CASE_HANDLER"; "PAYMENT_RECORDER" ]
            "HUMAN", IdentityRealm.stewardSubject, "Published steward", [ "DATA_STEWARD" ]
            "HUMAN", IdentityRealm.readerSubject, "Published reader", [ "CASE_READER" ]
            "HUMAN",
            IdentityRealm.editorSubject,
            "Published editor",
            [ "CASE_HANDLER"; "PAYMENT_RECORDER" ]
        ]
        |> List.collect (fun (kind, subject, displayName, roles) ->
            let operation = id ()

            frame
                "operation.execute"
                {|
                    operationId = operation
                    task = "people.register"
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
                            ]
                |}
            :: (roles
                |> List.mapi (fun index role -> grantFrame operation (int64 index + 1L) role)))

    registrations

let internal requireAcceptedReplies expected (result: ProcessRunner.Result) =
    Expect.equal result.ExitCode 0 "Published CLI session exit"
    Expect.equal result.StandardError.Length 0 "No private diagnostics"
    let lines = UTF8Encoding(false, true).GetString(result.StandardOutput).Split('\n')
    Expect.equal lines[lines.Length - 1] "" "Every reply ends with a newline"
    Expect.equal (lines.Length - 1) expected "One reply for every people frame"

    for line in lines[.. lines.Length - 2] do
        let admitted =
            ClaimGrind.Cli.Frames.decode (Encoding.UTF8.GetBytes line)
            |> Result.defaultWith (fun _ ->
                failtest "Setup output is an admitted closed reply frame")

        use document = JsonDocument.Parse(line)
        let reply = document.RootElement

        if ClaimGrind.Cli.Frames.exitCode admitted <> 0 then
            let resultKind =
                match reply.GetProperty("result").TryGetProperty "outcome" with
                | true, outcome -> outcome.GetProperty("kind").GetString()
                | _ -> "local or host failure"

            failtestf
                "Setup frame exit %d (%s)"
                (ClaimGrind.Cli.Frames.exitCode admitted)
                resultKind

        let receipt = reply |> require "ACCEPTED"

        Expect.equal
            (reply.GetProperty("endpoint").GetString())
            "operation.execute"
            "Setup endpoint"

        Expect.equal (reply.GetProperty("delivery").GetString()) "DELIVERED" "Setup delivered"

        Expect.equal
            (reply.GetProperty("operationId").GetString())
            (receipt.GetProperty("operationId").GetString())
            "Setup receipt identity"

let setup fixture =
    // The published owner credential must postdate bootstrap publication by more
    // than the allowed clock lead. The issuer stamps it in whole seconds.
    System.Threading.Thread.Sleep(TimeSpan.FromSeconds 3.)
    let frames = setupFrames fixture

    let source =
        frames
        |> List.map (fun value -> Array.append value [| byte '\n' |])
        |> Array.concat

    let environment = interactiveEnvironment fixture "synthetic-owner" "valid"

    invoke fixture environment [ "batch" ] source 0
    |> requireAcceptedReplies frames.Length

    // Automation begins with new service tokens. Let their whole-second issuance
    // exceed the maximum provider clock lead after the fixture's admissions commit.
    System.Threading.Thread.Sleep(TimeSpan.FromSeconds 3.)
