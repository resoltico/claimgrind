module ClaimGrind.Tests.RecoveryJournalTests

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Text.Json
open System.Threading.Tasks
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

            let attemptPath =
                Directory.EnumerateFiles(root.FullName)
                |> Seq.find (fun file ->
                    file.EndsWith(
                        first.AttemptId.ToString("D") + ".json",
                        StringComparison.Ordinal
                    ))

            File.Delete attemptPath
            Directory.CreateDirectory attemptPath |> ignore

            Expect.equal
                (RecoveryJournal.list root.FullName None)
                (Ok { Records = [ second ]; Damaged = 1 })
                "A directory occupying an attempt path is damaged evidence"

            Expect.isError
                (RecoveryJournal.find root.FullName first.Scope first.AttemptId)
                "Lookup reports that the attempt slot is occupied by an invalid entry"

            Expect.isError
                (RecoveryJournal.remove root.FullName first)
                "Removal refuses an invalid attempt entry"

            Expect.isTrue (Directory.Exists attemptPath) "Removal preserves the invalid entry"
        finally
            root.Delete true)

let private journalDirectoryMode =
    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute

let private publishAttemptAs (runAs: string option) scratch stateHome mask =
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

    if runAs.IsSome then
        File.SetUnixFileMode(
            script,
            UnixFileMode.UserRead
            ||| UnixFileMode.UserWrite
            ||| UnixFileMode.GroupRead
            ||| UnixFileMode.OtherRead
        )

    let start =
        ProcessStartInfo(
            "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    runAs
    |> Option.iter (fun user ->
        start.UserName <- user
        start.Environment["HOME"] <- scratch
        start.Environment["DOTNET_CLI_HOME"] <- scratch)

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

        if line = "published" then
            child.Kill true
            Expect.isTrue (child.WaitForExit 5000) "The owned process was terminated"
            Ok()
        else
            Expect.isTrue (child.WaitForExit 5000) "The refused publisher exited"
            Error(errors.GetAwaiter().GetResult())
    finally
        if not child.HasExited then
            child.Kill true

        child.WaitForExit(5000) |> ignore

let private publishAttempt scratch stateHome mask =
    publishAttemptAs None scratch stateHome mask


let private publicListing stateHome format =
    let binary = typeof<RecoveryIdentity>.Assembly.Location

    let listing =
        ProcessStartInfo(
            "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    CliProcessEnvironment.clearInherited listing
    listing.Environment["XDG_STATE_HOME"] <- stateHome

    for argument in [ binary; "recovery"; "list"; "--format"; format ] do
        listing.ArgumentList.Add argument

    BoundedProcess.run listing None 1048576 8000

let private expectPublicListing stateHome expected =
    let read = publicListing stateHome "json"
    Expect.equal read.ExitCode 0 "The public CLI reads the journal after abrupt termination"
    Expect.isEmpty read.StandardError "Recovery listing emits no error"

    Expect.equal
        (Codec.decode 1048576 CliSchemas.recoveryList read.StandardOutput)
        (Ok { Records = expected; Damaged = 0 })
        "The public CLI lists exactly the complete attempts"

let private publishAndList scratch stateHome mask =
    match publishAttempt scratch stateHome mask with
    | Error errors -> failtest ("Publisher setup failed: " + errors)
    | Ok() ->
        let directory = Path.Combine(stateHome, "claimgrind")

        Expect.equal
            (File.GetUnixFileMode directory)
            journalDirectoryMode
            "The journal directory is private"

        expectPublicListing stateHome [ record "10000000-0000-7000-8000-000000000004" ]

        Expect.isEmpty
            (Directory.GetFiles(directory, ".attempt-*"))
            "Publication leaves no temporary write"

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

let private parentSyncRetry () =
    let owned = Directory.CreateTempSubdirectory "claimgrind-journal-parent-"

    try
        let stateHome =
            Directory.CreateDirectory(Path.Combine(owned.FullName, "state")).FullName

        let blockedMode = UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
        File.SetUnixFileMode(stateHome, blockedMode)

        try
            let readable =
                try
                    Directory.GetFileSystemEntries stateHome |> ignore
                    true
                with :? UnauthorizedAccessException ->
                    false

            if readable then
                // Elevated processes can read mode-0300 directories. Exercise their successful path.
                publishAndList owned.FullName stateHome 0o077u
            else
                let journal = Path.Combine(stateHome, "claimgrind")

                Expect.isError
                    (publishAttempt owned.FullName stateHome 0o077u)
                    "An unreadable parent refuses establishment"

                Expect.equal
                    (File.GetUnixFileMode journal)
                    journalDirectoryMode
                    "The first publisher created the journal"

                Expect.isEmpty (Directory.GetFileSystemEntries journal) "Refusal leaves no attempt"

                Expect.isError
                    (publishAttempt owned.FullName stateHome 0o077u)
                    "An immediate retry still requires the parent sync"

                expectPublicListing stateHome []

                let concurrent =
                    Directory.CreateDirectory(Path.Combine(owned.FullName, "concurrent")).FullName

                File.SetUnixFileMode(concurrent, blockedMode)

                try
                    let attempts =
                        [| 1; 2 |]
                        |> Array.map (fun writer ->
                            let scratch =
                                Directory
                                    .CreateDirectory(Path.Combine(owned.FullName, string writer))
                                    .FullName

                            Task.Run(fun () -> publishAttempt scratch concurrent 0o077u))

                    for attempt in Task.WhenAll(attempts).GetAwaiter().GetResult() do
                        Expect.isError
                            attempt
                            "A concurrent creator cannot bypass the required parent sync"

                    expectPublicListing concurrent []
                finally
                    File.SetUnixFileMode(concurrent, journalDirectoryMode)

                let ancestor =
                    Directory.CreateDirectory(Path.Combine(owned.FullName, "ancestor")).FullName

                let nested = Directory.CreateDirectory(Path.Combine(ancestor, "state")).FullName
                File.SetUnixFileMode(ancestor, blockedMode)

                try
                    Expect.isError
                        (publishAttempt owned.FullName nested 0o077u)
                        "An unreadable ancestor also prevents acknowledgement"

                    expectPublicListing nested []
                finally
                    File.SetUnixFileMode(ancestor, journalDirectoryMode)

                publishAndList owned.FullName nested 0o077u
        finally
            File.SetUnixFileMode(stateHome, journalDirectoryMode)

        publishAndList owned.FullName stateHome 0o077u
    finally
        owned.Delete true

[<DllImport("libc", EntryPoint = "open", SetLastError = true)>]
extern int private openReadOnly(string path, int flags)

[<DllImport("libc", EntryPoint = "close")>]
extern int private closeDescriptor(int descriptor)

[<DllImport("libc", EntryPoint = "geteuid")>]
extern uint32 private effectiveUserId()

[<DllImport("libc", EntryPoint = "chown", SetLastError = true)>]
extern int private changeOwner(string path, uint32 owner, int group)

let private nobodyId () =
    let start =
        ProcessStartInfo("id", UseShellExecute = false, RedirectStandardOutput = true)

    start.ArgumentList.Add "-u"
    start.ArgumentList.Add "nobody"
    use child = Process.Start(start) |> nonNull
    let output = child.StandardOutput.ReadToEnd()
    Expect.isTrue (child.WaitForExit 5000) "The unprivileged account lookup finishes"
    Expect.equal child.ExitCode 0 "The test host supplies an unprivileged account"
    uint32 (Int64.Parse(output.Trim(), Globalization.CultureInfo.InvariantCulture))

let private readOnlyOpenError path runAs =
    match runAs with
    | None ->
        let descriptor = openReadOnly (path, 0)
        let errno = Marshal.GetLastPInvokeError()

        if descriptor >= 0 then
            closeDescriptor descriptor |> ignore

        descriptor < 0, errno
    | Some user ->
        let start =
            ProcessStartInfo(
                "python3",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        start.UserName <- user
        start.ArgumentList.Add "-c"

        start.ArgumentList.Add
            "import os,sys\ntry:\n d=os.open(sys.argv[1],os.O_RDONLY); os.close(d); print(0)\nexcept OSError as error:\n print(error.errno)"

        start.ArgumentList.Add path
        use child = Process.Start(start) |> nonNull
        let output = child.StandardOutput.ReadToEnd()
        let errors = child.StandardError.ReadToEnd()
        Expect.isTrue (child.WaitForExit 5000) "The independent open probe finishes"
        Expect.equal child.ExitCode 0 ("The independent open probe runs: " + errors)
        let errno = Int32.Parse(output.Trim(), Globalization.CultureInfo.InvariantCulture)
        errno <> 0, errno

let private physicalAncestorThroughAlias () =
    let owned = Directory.CreateTempSubdirectory "claimgrind-journal-physical-"

    try
        let physical =
            Directory.CreateDirectory(Path.Combine(owned.FullName, "physical")).FullName

        let aliases =
            Directory.CreateDirectory(Path.Combine(owned.FullName, "aliases")).FullName

        let stateHome = Path.Combine(physical, "unpublished-state")
        let alias = Path.Combine(aliases, "state")
        Directory.CreateSymbolicLink(alias, stateHome) |> ignore

        let runAs =
            if effectiveUserId () = 0u then
                let owner = nobodyId ()

                for path in [ owned.FullName; aliases; physical ] do
                    Expect.equal
                        (changeOwner (path, owner, -1))
                        0
                        "The unprivileged publisher owns its test directory"

                Some "nobody"
            else
                None

        let blockedMode = UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
        File.SetUnixFileMode(physical, blockedMode)

        try
            let refused, errno = readOnlyOpenError physical runAs
            Expect.isTrue refused "The physical ancestor refuses an independent read-only open"
            Expect.equal errno 13 "The read-only open fails with EACCES"

            let journal = Path.Combine(stateHome, "claimgrind")

            for destination in [ stateHome; stateHome; alias ] do
                match publishAttemptAs runAs owned.FullName destination 0o077u with
                | Error errors ->
                    Expect.stringContains
                        errors
                        "Owned journal publication refused."
                        "The publisher reached the journal and refused establishment"
                | Ok() ->
                    failtest "The publisher acknowledged without syncing its physical ancestor"

                Expect.isTrue (Directory.Exists journal) "The journal has been created"
                Expect.isEmpty (Directory.GetFileSystemEntries journal) "Refusal stages no attempt"
        finally
            File.SetUnixFileMode(physical, journalDirectoryMode)

        Expect.isOk
            (publishAttemptAs runAs owned.FullName alias 0o077u)
            "Restored access permits the unprivileged publisher"

        Expect.equal
            (File.GetUnixFileMode(Path.Combine(stateHome, "claimgrind")))
            journalDirectoryMode
            "The journal remains private"

        Expect.isEmpty
            (Directory.GetFiles(Path.Combine(stateHome, "claimgrind"), ".attempt-*"))
            "Publication leaves no temporary write"

        expectPublicListing alias [ record "10000000-0000-7000-8000-000000000004" ]
        expectPublicListing stateHome [ record "10000000-0000-7000-8000-000000000004" ]
    finally
        owned.Delete true

[<Tests>]
let publicListingAdmission =
    testCase "public recovery listing distinguishes absent and invalid journal paths" (fun () ->
        let owned = Directory.CreateTempSubdirectory "claimgrind-journal-admission-"

        try
            let identity = record "10000000-0000-7000-8000-000000000004"

            for case in
                [
                    "absent"
                    "file"
                    "dangling"
                    "directory-link"
                    "private"
                    "public"
                    "ancestor-file"
                    "ancestor-link"
                ] do
                let home = Directory.CreateDirectory(Path.Combine(owned.FullName, case)).FullName

                let stateHome =
                    if case.StartsWith("ancestor-", StringComparison.Ordinal) then
                        Path.Combine(home, "ancestor", "state")
                    else
                        home

                let journal = Path.Combine(stateHome, "claimgrind")

                match case with
                | "file" -> File.WriteAllText(journal, "preserve this file")
                | "dangling" ->
                    Directory.CreateSymbolicLink(journal, Path.Combine(home, "missing")) |> ignore
                | "directory-link" -> Directory.CreateSymbolicLink(journal, home) |> ignore
                | "private" -> Directory.CreateDirectory(journal, journalDirectoryMode) |> ignore
                | "public" ->
                    Directory.CreateDirectory journal |> ignore
                    File.SetUnixFileMode(journal, journalDirectoryMode ||| UnixFileMode.OtherRead)
                | "ancestor-file" ->
                    File.WriteAllText(Path.Combine(home, "ancestor"), "preserve this ancestor")
                | "ancestor-link" ->
                    Directory.CreateSymbolicLink(
                        Path.Combine(home, "ancestor"),
                        Path.Combine(home, "missing")
                    )
                    |> ignore
                | _ -> ()

                if case = "absent" || case = "private" then
                    expectPublicListing stateHome []
                    let text = publicListing stateHome "text"
                    Expect.equal text.ExitCode 0 case
                    Expect.isEmpty text.StandardError case
                    Expect.isNonEmpty text.StandardOutput case

                    Expect.equal
                        (RecoveryJournal.find journal identity.Scope identity.AttemptId)
                        (Ok None)
                        case
                else
                    let json = publicListing stateHome "json"
                    Expect.equal json.ExitCode 3 case
                    Expect.isEmpty json.StandardError case
                    use frame = JsonDocument.Parse json.StandardOutput

                    let code =
                        frame.RootElement
                            .GetProperty("result")
                            .GetProperty("localFailure")
                            .GetProperty("code")

                    Expect.equal (code.GetString()) "RECOVERY_UNAVAILABLE" case

                    let text = publicListing stateHome "text"
                    Expect.equal text.ExitCode 3 case
                    Expect.isEmpty text.StandardOutput case
                    Expect.isNonEmpty text.StandardError case

                    Expect.isError
                        (RecoveryJournal.find journal identity.Scope identity.AttemptId)
                        case

                    Expect.isError (RecoveryJournal.remove journal identity) case

                match case with
                | "file" -> Expect.equal (File.ReadAllText journal) "preserve this file" case
                | "dangling" ->
                    Expect.equal
                        (DirectoryInfo journal).LinkTarget
                        (Path.Combine(home, "missing"))
                        case
                | "directory-link" -> Expect.equal (DirectoryInfo journal).LinkTarget home case
                | "public" ->
                    Expect.equal
                        (File.GetUnixFileMode journal)
                        (journalDirectoryMode ||| UnixFileMode.OtherRead)
                        case
                | "ancestor-file" ->
                    Expect.equal
                        (File.ReadAllText(Path.Combine(home, "ancestor")))
                        "preserve this ancestor"
                        case
                | "ancestor-link" ->
                    Expect.equal
                        (DirectoryInfo(Path.Combine(home, "ancestor"))).LinkTarget
                        (Path.Combine(home, "missing"))
                        case
                | _ -> ()
        finally
            owned.Delete true)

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
            testCase
                "immediate and concurrent journal publishers all require a successful parent sync"
                parentSyncRetry
            testCase
                "an alias cannot skip syncing its unreadable physical ancestor"
                physicalAncestorThroughAlias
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
