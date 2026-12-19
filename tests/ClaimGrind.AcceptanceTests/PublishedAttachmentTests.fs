module ClaimGrind.AcceptanceTests.PublishedAttachmentTests

open System
open System.IO
open System.Security.Cryptography
open System.Threading
open System.Text
open System.Text.Json
open Expecto
open ClaimGrind.Domain
open CliCalls

let private qualify () =
    task {
        use fixture = new PublishedFixture.Fixture()
        do! fixture.Start()
        setup fixture
        let environment = interactiveEnvironment fixture "synthetic-owner" "valid"
        let add = id ()
        let caseId = id ()
        let withdrawal = id ()

        let opened =
            frame
                "operation.execute"
                (caseSubmission
                    caseId
                    ""
                    0L
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values ClaimGrind.TestSupport.DomainInputs.registration
                    )))
            |> fun source -> run fixture fixture.Environment source 0
            |> require "ACCEPTED"

        let reference =
            opened.GetProperty("subject").GetProperty("caseReference").GetString()
            |> nonNull

        let sourcePath = Path.Combine(fixture.Directory, "source  evidence.txt")
        let destination = Path.Combine(fixture.Directory, "downloaded evidence.txt")
        let content = Array.init 1_048_577 (fun index -> byte (index % 256))
        File.WriteAllBytes(sourcePath, content)

        let cli arguments expected =
            let result = invoke fixture environment arguments Array.empty expected
            Expect.equal result.ExitCode expected "Published attachment command exit"
            result

        let machineFrame arguments expected delivery =
            let reply = cli (arguments @ [ "--format"; "json" ]) expected |> parse expected

            Expect.equal
                (reply.GetProperty("endpoint").GetString())
                "operation.execute"
                "One execution frame"

            Expect.equal
                (reply.GetProperty("delivery").GetString())
                delivery
                "Execution delivery state"

            reply

        let machine arguments expected outcome delivery =
            machineFrame arguments expected delivery |> require outcome

        let addArguments =
            [
                "attachment"
                "add"
                reference
                "--file"
                sourcePath
                "--confirm"
                "yes"
                "--operation-id"
                add
            ]

        let review = cli (addArguments @ [ "--preview"; "--format"; "text" ]) 0

        Expect.stringContains
            (Encoding.UTF8.GetString review.StandardOutput)
            "Stored as source evidence.txt (from source  evidence.txt)."
            "The CLI review shows the supplied and portable filenames"

        let uploaded = machine addArguments 0 "ACCEPTED" "DELIVERED"

        Expect.stringContains
            (uploaded.GetRawText())
            "source evidence.txt"
            "Reviewed portable basename"

        Expect.isFalse (uploaded.GetRawText().Contains sourcePath) "Local path stays private"
        machine addArguments 0 "ALREADY_ACCEPTED" "DELIVERED" |> ignore

        let duplicateArguments =
            (addArguments |> List.take (addArguments.Length - 1)) @ [ id () ]

        let expectPreflightRefusal code arguments =
            let reply = machineFrame arguments 2 "NOT_SENT"
            let preparation = reply.GetProperty("result").GetProperty("preparationFailure")

            Expect.equal
                (preparation.GetProperty("step").GetString())
                "ATTACHMENT_PREVIEW"
                "The refusal came from review"

            let cause = preparation.GetProperty "cause"

            Expect.equal
                (cause.GetProperty("kind").GetString())
                "CORE_REFUSAL"
                "A Core refusal preserves its kind"

            Expect.equal
                (cause.GetProperty("diagnostic").GetProperty("code").GetString())
                code
                "Review refuses before upload or withdrawal"

        expectPreflightRefusal "ATTACHMENT_DUPLICATE" duplicateArguments

        let blockedPath = Path.Combine(fixture.Directory, "blocked evidence.exe")
        let blockedId = id ()
        File.WriteAllText(blockedPath, "Synthetic attachment for testing filename policy.")

        let blocked =
            machine
                [
                    "attachment"
                    "add"
                    reference
                    "--file"
                    blockedPath
                    "--confirm"
                    "yes"
                    "--operation-id"
                    blockedId
                ]
                2
                "REJECTED"
                "NOT_SENT"

        Expect.stringContains
            (blocked.GetRawText())
            "ATTACHMENT_TYPE_REFUSED"
            "CLI preflight returns the typed name violation"

        let current =
            verb fixture environment [ "case"; "attachments"; reference ] 0
            |> require "SUCCEEDED"
            |> fun data -> data.GetProperty "items"

        Expect.equal (current.GetArrayLength()) 1 "Current list has one accepted attachment"

        Expect.equal
            (current[0].GetProperty("attachmentId").GetString())
            add
            "ID follows the accepting operation"

        Expect.equal
            (current[0].GetProperty("delivery").GetProperty("name").GetString())
            "source evidence.txt"
            "Portable filename"

        let details = cli [ "case"; "attachments"; reference; "--details" ] 0

        Expect.stringContains
            (Encoding.UTF8.GetString details.StandardOutput)
            add
            "The list supplies a downloadable ID"

        let download = [ "attachment"; "download"; reference; add; "--output"; destination ]
        cli download 0 |> ignore

        Expect.sequenceEqual
            (File.ReadAllBytes destination)
            content
            "Exact complete published download"

        Expect.equal
            (File.GetUnixFileMode destination)
            (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            "Complete file is published privately"

        let mutable observedContext = 0

        fixture.TransformNextReply(
            "/api/context",
            fun bytes ->
                Interlocked.Increment(&observedContext) |> ignore
                bytes
        )

        let directory = Path.Combine(fixture.Directory, "existing-directory")
        Directory.CreateDirectory directory |> ignore
        let dangling = Path.Combine(fixture.Directory, "dangling-link")
        let symlink = Path.Combine(fixture.Directory, "symlink")

        File.CreateSymbolicLink(dangling, Path.Combine(fixture.Directory, "absent"))
        |> ignore

        File.CreateSymbolicLink(symlink, destination) |> ignore

        for occupied in [ destination; directory; dangling; symlink ] do
            let result =
                cli [ "attachment"; "download"; reference; add; "--output"; occupied ] 64

            Expect.stringContains
                (Encoding.UTF8.GetString result.StandardError)
                "The output path already exists."
                "Every occupied entry is refused locally"

        let missing = Path.Combine(fixture.Directory, "missing-directory-output")
        let directoryForm = missing + string Path.DirectorySeparatorChar

        let invalid =
            cli [ "attachment"; "download"; reference; add; "--output"; directoryForm ] 64

        Expect.stringContains
            (Encoding.UTF8.GetString invalid.StandardError)
            "Choose a valid output path in an existing directory."
            "Directory-form paths are invalid as file destinations"

        Expect.isFalse
            (File.Exists missing || Directory.Exists missing)
            "The stripped path is unused"

        Expect.equal
            (Volatile.Read(&observedContext))
            0
            "Local destination refusals never reach the service"

        Expect.sequenceEqual
            (File.ReadAllBytes destination)
            content
            "Existing destination survives another download"

        let substitute = Array.map (fun value -> value ^^^ 0xB1uy) content
        let selfConsistent = Convert.ToBase64String(SHA256.HashData substitute)
        let substituted = Path.Combine(fixture.Directory, "substituted.txt")
        let mutable substitutions = 0

        fixture.TransformNextReplyWithHeaders(
            "/api/attachment.download",
            fun actual ->
                Expect.equal actual content "The live response really contains the selected bytes"
                Interlocked.Increment(&substitutions) |> ignore
                substitute, [ "Content-Digest", "sha-256=:" + selfConsistent + ":" ]
        )

        cli [ "attachment"; "download"; reference; add; "--output"; substituted ] 3
        |> ignore

        Expect.equal (Volatile.Read(&substitutions)) 1 "The published CLI received the substitute"

        Expect.equal
            (Volatile.Read(&observedContext))
            1
            "A usable destination passes the context and authorization boundary"

        Expect.isFalse
            (File.Exists substituted)
            "Same-size bytes with their own digest cannot publish under the selected name"

        let withdrawalArguments =
            [
                "attachment"
                "withdraw"
                "--case-id"
                caseId
                add
                "--confirm"
                "yes"
                "--operation-id"
                withdrawal
            ]

        machine withdrawalArguments 0 "ACCEPTED" "DELIVERED" |> ignore
        machine withdrawalArguments 0 "ALREADY_ACCEPTED" "DELIVERED" |> ignore

        let refusedId = id ()

        expectPreflightRefusal
            "RESOURCE_UNAVAILABLE"
            [
                "attachment"
                "withdraw"
                reference
                add
                "--confirm"
                "yes"
                "--operation-id"
                refusedId
            ]

        let shell =
            PublishedProcesses.start
                "python3"
                [
                    Path.Combine(
                        fixture.Root,
                        "tests/ClaimGrind.AcceptanceTests/AttachmentShellProbe.py"
                    )
                    fixture.Cli
                    reference
                    caseId
                    add
                    withdrawal
                    id ()
                    blockedPath
                    id ()
                ]
                environment

        let shellResult = PublishedProcesses.run 45000 shell None

        Expect.equal
            shellResult.ExitCode
            0
            "Published terminal shell adjudicates withdrawal retries and refused attachment types"

        let removed =
            verb fixture environment [ "case"; "attachments"; reference ] 0
            |> require "SUCCEEDED"

        Expect.equal
            (removed.GetProperty("items").GetArrayLength())
            0
            "Withdrawal closes the current list"

        let after = Path.Combine(fixture.Directory, "unavailable.txt")
        cli [ "attachment"; "download"; reference; add; "--output"; after ] 2 |> ignore
        Expect.isFalse (File.Exists after) "Refusal cannot create a destination"

        let original = lookupReceipt fixture add

        let originalText = original.GetRawText()

        Expect.isFalse
            (originalText.Contains "source evidence.txt")
            "Fresh receipt masks withdrawn filename"

        let hash = SHA256.HashData content |> Convert.ToHexStringLower

        Expect.isFalse
            (originalText.Contains hash)
            "Withdrawn history withholds the delivery digest"

        do! fixture.StopAndCaptureWeb(TimeSpan.FromSeconds 30.)

        let logs = Path.Combine(fixture.Directory, "web-writer.stderr")

        for name in [ "web.stderr"; "web-writer.stderr" ] do
            Expect.isFalse
                ((File.ReadAllText(Path.Combine(fixture.Directory, name))).Contains hash)
                "Transfer digests stay out of front and writer request logs"

        let requestsFor (operationId: string) =
            File.ReadLines logs
            |> Seq.filter (fun line -> line.Contains(operationId, StringComparison.Ordinal))
            |> Seq.choose (fun line ->
                use document = JsonDocument.Parse line
                let root = document.RootElement

                match root.TryGetProperty "operationId", root.TryGetProperty "endpoint" with
                | (true, operation), (true, endpoint) when operation.GetString() = operationId ->
                    endpoint.GetString() |> Option.ofObj
                | _ -> None)
            |> Seq.toList

        Expect.equal
            (requestsFor refusedId)
            [ "operation.preview" ]
            "The server observed no execute for preflight-only refusal"

        Expect.isTrue
            (requestsFor blockedId |> List.forall ((=) "operation.preview"))
            "The CLI rejected the blocked attachment type before upload"

        fixture.Complete()
    }

[<Tests>]
let tests =
    testCaseAsync
        "published CLI attachment review, shell, exact download and withdrawal"
        (async { do! qualify () |> Async.AwaitTask })
