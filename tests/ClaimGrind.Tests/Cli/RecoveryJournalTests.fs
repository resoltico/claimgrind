module ClaimGrind.Tests.RecoveryJournalTests

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open Expecto
open ClaimGrind.Cli
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Wire
open ClaimGrind.TestSupport

let private record (attempt: string) : RecoveryIdentity =
    {
        ServiceOrigin = "https://service.example"
        InstallationId = Guid.Parse "10000000-0000-7000-8000-000000000001"
        ActorId = Guid.Parse "10000000-0000-7000-8000-000000000002"
        AttemptId = Guid.Parse attempt
        OperationId = Guid.Parse "10000000-0000-7000-8000-000000000003"
        Task = "case.open"

    }

[<Tests>]
let everyMutation =
    testCase "every human mutation task round-trips through the CLI recovery journal" (fun () ->
        let root = Directory.CreateTempSubdirectory "claimgrind-journal-tasks-"

        try
            let kinds =
                TaskDeclarations.all
                |> List.choose (fun declaration -> declaration.Ledger |> Option.map _.Id)

            Expect.isNonEmpty kinds "The actual human task inventory is exercised"

            for kind in kinds do
                let identity =
                    { record (Guid.NewGuid().ToString("D")) with
                        Task = TaskId.token kind
                    }

                Expect.isOk (RecoveryJournal.save root.FullName identity) (TaskId.token kind)

                let read =
                    RecoveryJournal.list root.FullName (Some identity.Scope)
                    |> Result.defaultWith (fun () -> failtest "Journal read failed")

                Expect.contains
                    read.Records
                    identity
                    "The declared task identity survives restart decoding"
        finally
            root.Delete true)

[<Tests>]
let tests =
    testList
        "native recovery journal"
        [
            testCase
                "private attempt files retain identity only and concurrent operation IDs do not overwrite"
                (fun () ->
                    let root = Directory.CreateTempSubdirectory "claimgrind-recovery-test-"

                    try
                        let directory = Path.Combine(root.FullName, "journal")
                        let first = record "10000000-0000-7000-8000-000000000004"
                        let second = record "10000000-0000-7000-8000-000000000005"

                        Expect.isOk
                            (RecoveryJournal.save directory first)
                            "First attempt publishes"

                        Expect.isOk
                            (RecoveryJournal.save directory second)
                            "Second process/attempt key publishes independently"

                        Expect.isOk
                            (RecoveryJournal.save directory first)
                            "The same owned attempt is idempotent"

                        Expect.equal
                            (File.GetUnixFileMode directory)
                            (UnixFileMode.UserRead
                             ||| UnixFileMode.UserWrite
                             ||| UnixFileMode.UserExecute)
                            "Private directory"

                        let files = Directory.GetFiles directory
                        Expect.hasLength files 2 "Only committed per-attempt files remain"

                        for file in files do
                            Expect.equal
                                (File.GetUnixFileMode file)
                                (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                                "Private file"

                            use json = JsonDocument.Parse(File.ReadAllBytes file)

                            Expect.equal
                                (json.RootElement.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq)
                                (Set.ofList
                                    [
                                        "format"
                                        "serviceOrigin"
                                        "installationId"
                                        "actorId"
                                        "attemptId"
                                        "operationId"
                                        "task"

                                    ])
                                "Exact identity-only grammar"

                        Expect.equal
                            (RecoveryJournal.list directory (Some first.Scope))
                            (Ok
                                {
                                    Records = [ first; second ]
                                    Damaged = 0
                                })
                            "Restart listing finds both attempts"

                        Expect.isOk
                            (RecoveryJournal.remove directory first)
                            "Clear only the owned attempt"

                        Expect.equal
                            (RecoveryJournal.list directory (Some first.Scope))
                            (Ok { Records = [ second ]; Damaged = 0 })
                            "The other attempt survives"

                        Expect.equal
                            (RecoveryJournal.list
                                directory
                                (Some
                                    { first.Scope with
                                        ActorId = Guid.NewGuid()
                                    }))
                            (Ok { Records = []; Damaged = 0 })
                            "Another actor cannot list these records"

                        Expect.equal
                            (RecoveryJournal.list
                                directory
                                (Some
                                    { first.Scope with
                                        InstallationId = Guid.NewGuid()
                                    }))
                            (Ok { Records = []; Damaged = 0 })
                            "Another installation cannot list these records"
                    finally
                        root.Delete true)
            testCase
                "unsafe state paths and failed publication refuse without an exposed record"
                (fun () ->
                    let location state home =
                        RecoveryJournal.location (function
                            | "XDG_STATE_HOME" -> state
                            | "HOME" -> home
                            | _ -> None)

                    Expect.equal
                        (location (Some "relative") (Some "/absolute"))
                        (Error(
                            ClientFailure.RecoveryRootNotAbsolute RecoveryRootSetting.XdgStateHome
                        ))
                        "An explicit relative state root refuses even with an absolute HOME"

                    Expect.equal
                        (location (Some "") (Some "relative"))
                        (Error(ClientFailure.RecoveryRootNotAbsolute RecoveryRootSetting.Home))
                        "The HOME fallback identifies its own setting"

                    Expect.equal
                        (location None (Some "/absolute"))
                        (Ok "/absolute/.local/state/claimgrind")
                        "The absent state root uses the absolute HOME fallback"

                    Expect.equal
                        (location (Some "/explicit") (Some "/fallback"))
                        (Ok "/explicit/claimgrind")
                        "An absolute explicit root takes precedence"

                    let root = Directory.CreateTempSubdirectory "claimgrind-recovery-refusal-"

                    try
                        File.SetUnixFileMode(
                            root.FullName,
                            UnixFileMode.UserRead
                            ||| UnixFileMode.UserWrite
                            ||| UnixFileMode.UserExecute
                            ||| UnixFileMode.OtherRead
                        )

                        Expect.isError
                            (RecoveryJournal.save
                                root.FullName
                                (record "10000000-0000-7000-8000-000000000004"))
                            "Public application directories refuse"

                        Expect.isEmpty
                            (Directory.GetFiles root.FullName)
                            "No partial publication or temporary write remains"
                    finally
                        root.Delete true)
        ]

[<Tests>]
let localListing =
    testCase "local recovery listing reads owned attempts without a remote scope" (fun () ->
        let root = Directory.CreateTempSubdirectory "claimgrind-offline-journal-"

        try
            let first = record "10000000-0000-7000-8000-000000000004"

            let second =
                { record "10000000-0000-7000-8000-000000000005" with
                    ActorId = Guid.NewGuid()
                }

            Expect.isOk (RecoveryJournal.save root.FullName first) "Publish the first attempt"

            Expect.isOk
                (RecoveryJournal.save root.FullName second)
                "Publish another actor's attempt"

            Expect.equal
                (RecoveryJournal.list root.FullName None)
                (Ok
                    {
                        Records = [ first; second ]
                        Damaged = 0
                    })
                "The local user can list the private attempts while offline"

            Expect.equal
                (RecoveryJournal.find root.FullName first.Scope second.AttemptId)
                (Ok None)
                "Remote checks still require the authenticated attempt scope"
        finally
            root.Delete true)

let private journalDirectoryMode =
    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute

let private publishAndList scratch stateHome mask =
    let directory = Path.Combine(stateHome, "claimgrind")
    let script = Path.Combine(scratch, "publisher.fsx")
    let binary = typeof<RecoveryIdentity>.Assembly.Location
    let testBinary = System.Reflection.Assembly.GetExecutingAssembly().Location
    let quote (text: string) = JsonSerializer.Serialize text

    File.WriteAllText(
        script,
        "#I "
        + quote (Path.GetDirectoryName binary |> nonNull)
        + "\n#I "
        + quote (Path.GetDirectoryName testBinary |> nonNull)
        + "\n#r "
        + quote testBinary
        + "\nClaimGrind.Tests.RecoveryJournalProcess.publish fsi.CommandLineArgs[1] (System.UInt32.Parse fsi.CommandLineArgs[2])\n"
    )

    let start =
        ProcessStartInfo(
            "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    for argument in [ "fsi"; "--nologo"; "--exec"; script; directory; string mask ] do
        start.ArgumentList.Add argument

    use child = Process.Start(start) |> nonNull
    let errors = child.StandardError.ReadToEndAsync()

    try
        let line =
            child.StandardOutput
                .ReadLineAsync()
                .WaitAsync(TimeSpan.FromSeconds 30.)
                .GetAwaiter()
                .GetResult()

        if line <> "published" then
            child.WaitForExit(5000) |> ignore
            failtest ("Publisher setup failed: " + errors.GetAwaiter().GetResult())

        child.Kill true
        Expect.isTrue (child.WaitForExit 5000) "The owned process was terminated"

        let expected = record "10000000-0000-7000-8000-000000000004"

        Expect.equal
            (File.GetUnixFileMode directory)
            journalDirectoryMode
            "The journal directory is private"

        let listing =
            ProcessStartInfo(
                "dotnet",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        CliProcessEnvironment.clearInherited listing
        listing.Environment["XDG_STATE_HOME"] <- stateHome

        for argument in [ binary; "recovery"; "list"; "--format"; "json" ] do
            listing.ArgumentList.Add argument

        let read = BoundedProcess.run listing None 1048576 8000
        Expect.equal read.ExitCode 0 "The public CLI reads the journal after abrupt termination"
        Expect.isEmpty read.StandardError "Recovery listing emits no error"

        Expect.equal
            (Codec.decode 1048576 CliSchemas.recoveryList read.StandardOutput)
            (Ok { Records = [ expected ]; Damaged = 0 })
            "The acknowledged attempt is complete and readable to the public CLI"

        Expect.isEmpty
            (Directory.GetFiles(directory, ".attempt-*"))
            "Publication leaves no temporary write"
    finally
        if not child.HasExited then
            child.Kill true

        child.WaitForExit(5000) |> ignore

let private publishedAttempt mask precreate =
    let owned = Directory.CreateTempSubdirectory "claimgrind-journal-process-"

    try
        let stateHome = Path.Combine(owned.FullName, "state")

        if precreate then
            Directory.CreateDirectory(Path.Combine(stateHome, "claimgrind"), journalDirectoryMode)
            |> ignore

        publishAndList owned.FullName stateHome mask
    finally
        owned.Delete true

let private publishedThroughAlias withDecoy =
    let owned = Directory.CreateTempSubdirectory "claimgrind-journal-alias-"

    try
        let left = Directory.CreateDirectory(Path.Combine(owned.FullName, "left")).FullName

        let right =
            Directory.CreateDirectory(Path.Combine(owned.FullName, "right")).FullName

        let child = Directory.CreateDirectory(Path.Combine(right, "child")).FullName
        let redirect = Path.Combine(left, "redirect")
        Directory.CreateSymbolicLink(redirect, child) |> ignore

        let stateHome = Path.Combine(redirect, "..")
        let spelled = Path.Combine(stateHome, "claimgrind")
        let actual = Path.Combine(left, "claimgrind")
        let decoy = Path.Combine(right, "claimgrind")

        if withDecoy then
            Directory.CreateDirectory(decoy, journalDirectoryMode) |> ignore

        let assertDecoyUnchanged () =
            Expect.isEmpty (Directory.GetFileSystemEntries child) "No writes on the symlink side"

            if withDecoy then
                Expect.isEmpty (Directory.GetFileSystemEntries decoy) "The decoy remains empty"

                Expect.equal
                    (File.GetUnixFileMode decoy)
                    journalDirectoryMode
                    "The decoy mode is unchanged"
            else
                Expect.isFalse
                    (Directory.Exists decoy)
                    "Publication does not create a decoy directory"

        publishAndList owned.FullName stateHome 0o077u

        Expect.hasLength
            (Directory.GetFileSystemEntries actual)
            1
            "Only the published attempt is present"

        assertDecoyUnchanged ()

        let expected = record "10000000-0000-7000-8000-000000000004"

        Expect.equal
            (RecoveryJournal.find spelled expected.Scope expected.AttemptId)
            (Ok(Some expected))
            "Scoped lookup uses the same accepted spelling"

        Expect.isOk
            (RecoveryJournal.remove spelled expected)
            "Removal syncs the actual journal directory"

        Expect.isEmpty
            (Directory.GetFileSystemEntries actual)
            "Removal cleans up the actual attempt"

        assertDecoyUnchanged ()
    finally
        owned.Delete true

[<Tests>]
let processTermination =
    testList
        "recovery journal process durability"
        [
            testCase
                "abrupt termination preserves a readable attempt in a new private directory"
                (fun () -> publishedAttempt 0o077u false)
            testCase "an owner-masking umask still creates a readable recovery directory" (fun () ->
                publishedAttempt 0o177u false)
            testCase
                "an owner-masking umask still publishes a readable file in an existing journal"
                (fun () -> publishedAttempt 0o777u true)
            testCase
                "a symlink followed by a parent segment uses one journal path with no decoy"
                (fun () -> publishedThroughAlias false)
            testCase
                "a symlink followed by a parent segment leaves the decoy journal untouched"
                (fun () -> publishedThroughAlias true)
        ]

[<Tests>]
let strictFamilies =
    testList
        "native recovery family correlation"
        [
            testCase
                "old journal format errors preserve the owned file for deliberate recovery"
                (fun () ->
                    let root = Directory.CreateTempSubdirectory "claimgrind-journal-format-"

                    try
                        let directory = Path.Combine(root.FullName, "journal")
                        let identity = record "10000000-0000-7000-8000-000000000004"

                        Expect.isOk
                            (RecoveryJournal.save directory identity)
                            "Current format publishes"

                        let path = Directory.GetFiles directory |> Array.exactlyOne
                        let old = File.ReadAllText(path).Replace("\"format\":1", "\"format\":5")
                        File.WriteAllText(path, old)

                        let healthy =
                            { identity with
                                AttemptId = Guid.NewGuid()
                            }

                        Expect.isOk
                            (RecoveryJournal.save directory healthy)
                            "A healthy attempt still publishes"

                        Expect.equal
                            (RecoveryJournal.list directory (Some identity.Scope))
                            (Ok { Records = [ healthy ]; Damaged = 1 })
                            "Report the old record while still returning the healthy one"

                        Expect.isError
                            (RecoveryJournal.find directory identity.Scope identity.AttemptId)
                            "Direct lookup refuses the old grammar"

                        Expect.equal
                            (RecoveryJournal.find directory identity.Scope healthy.AttemptId)
                            (Ok(Some healthy))
                            "The damaged record does not block an exact healthy lookup"

                        Expect.equal (File.ReadAllText path) old "No silent conversion or deletion"
                    finally
                        root.Delete true)
        ]

[<Tests>]
let settlementContract =
    testCase "CLI recovery uses the authored shared settlement cases" (fun () ->
        let root = ClaimGrind.TestSupport.RepositoryRoot.find ()

        use cases =
            JsonDocument.Parse(
                File.ReadAllBytes(
                    Path.Combine(root, "tests", "fixtures", "operation-settlement.json")
                )
            )

        Expect.equal
            (cases.RootElement.GetArrayLength())
            (Vocabulary.all ReplyKind.vocabulary |> List.length)
            "The settlement control set is present"

        use examples =
            JsonDocument.Parse(
                File.ReadAllBytes(Path.Combine(root, "tests/fixtures/examples/responses.json"))
            )

        let replies =
            examples.RootElement.GetProperty("cases").EnumerateArray()
            |> Seq.filter (fun row -> row.GetProperty("valid").GetBoolean())
            |> Seq.choose (fun row ->
                let value = row.GetProperty("value")

                match value.TryGetProperty "representation" with
                | true, representation when representation.GetString() = "DATA" ->
                    let endpoint = row.GetProperty("endpoint").GetString() |> nonNull

                    let token =
                        value.GetProperty("outcome").GetProperty("kind").GetString() |> nonNull

                    Some(
                        (endpoint, token),
                        System.Text.Encoding.UTF8.GetBytes(value.GetRawText())
                    )
                | _ -> None)
            |> Map.ofSeq

        for item in cases.RootElement.EnumerateArray() do
            let token = item.GetProperty("observation").GetString() |> nonNull
            let kind = Vocabulary.tryParse ReplyKind.vocabulary token |> Option.get
            let consequence, _ = ChangeConsequence.reply kind
            let settlement = consequence.Settlement

            let boolean name =
                item.GetProperty(name: string).GetBoolean()

            Expect.equal consequence.MayHaveRecorded (boolean "mayHaveRecorded") token
            Expect.equal consequence.CanResendExact (boolean "canResendExact") token

            Expect.equal
                (ChangeConsequence.keepRecovery false consequence)
                (boolean "keepFreshRecovery")
                token

            Expect.equal
                (ChangeConsequence.keepRecovery true consequence)
                (boolean "keepPriorRecovery")
                token

            let endpoint = item.GetProperty("endpoint").GetString() |> nonNull

            let request =
                CliTransportFixture.frame endpoint
                |> Frames.withRepresentation Representation.Data

            let wire =
                replies
                |> Map.tryFind (endpoint, token)
                |> Option.defaultWith (fun () ->
                    failtestf "Missing %s example for %s" token endpoint)
                |> CliTransportFixture.echoedBody request
                |> StrictJson.read Limits.MaximumResponseBytes
                |> CaseBuilders.accepted

            let reply = CliReply.result request wire |> CaseBuilders.accepted

            let expectedDelivery =
                if boolean "mayHaveRecorded" then
                    DeliveryState.Uncertain
                else
                    DeliveryState.Delivered

            Expect.equal reply.Frame.Delivery expectedDelivery token
            Expect.equal reply.ExitCode (item.GetProperty("exitCode").GetInt32()) token

            use output = new MemoryStream()
            use errors = new MemoryStream()
            let delivery = FrameDelivery(output, errors, "en")
            delivery.BeforeDispatch request
            delivery.Write reply

            let frozen = System.Text.Encoding.UTF8.GetString(Frames.encodeInvocation request)
            let printed = System.Text.Encoding.UTF8.GetString(errors.ToArray())

            Expect.equal
                (printed.EndsWith(frozen + "\n", StringComparison.Ordinal))
                (boolean "retryFrame")
                token

            Expect.isTrue (output.Length > 0L) token

            Expect.equal
                (OperationSettlement.token settlement)
                (item.GetProperty("settlement").GetString() |> nonNull)
                token

            Expect.equal
                (OperationSettlement.isFinal settlement)
                (item.GetProperty("final").GetBoolean())
                token)
