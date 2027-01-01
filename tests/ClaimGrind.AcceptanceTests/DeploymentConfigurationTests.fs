module ClaimGrind.AcceptanceTests.DeploymentConfigurationTests

open System.Diagnostics
open System.IO
open Expecto
open ClaimGrind.TestSupport

let private stages =
    set
        [
            "configure"
            "readiness-negative"
            "build-and-start"
            "owner-login"
            "owner-context"
            "first-case"
            "restart"
            "restart-readiness"
            "restart-issuer"
            "restart-login"
            "restart-session"
            "restart-case"
            "logout"
            "qualified"
        ]

/// One line of ASCII that the script wrote about its run, if `admitted` accepts it.
let private evidence owned (name: string) limit admitted =
    try
        use source =
            new FileStream(
                Path.Combine(owned, name),
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite
            )

        let length = source.Length

        if length > limit then
            "unknown"
        else
            let bytes = Array.zeroCreate<byte>(int length)
            source.ReadExactly bytes
            let value = System.Text.Encoding.ASCII.GetString bytes
            let line = value.TrimEnd '\n'

            if admitted line && value = line + "\n" then
                line
            else
                "unknown"
    with
    | :? IOException
    | :? System.UnauthorizedAccessException -> "unavailable"

let private deploymentStage owned =
    evidence owned "deployment.progress" 32L stages.Contains

let private placePattern =
    System.Text.RegularExpressions.Regex @"\A[a-z-]{1,40}\.mjs:[0-9]{1,5}\z"

/// The lines of the script that failed, innermost first.
let private deploymentPlace owned =
    evidence owned "deployment.place" 320L (fun line ->
        line.Split ' ' |> Array.forall placePattern.IsMatch)

let private reportStage (diagnostics: TextWriter) owned =
    try
        diagnostics.WriteLine(
            $"Fresh Compose failure stage={deploymentStage owned}; place={deploymentPlace owned}."
        )
    with
    | :? IOException
    | :? System.ObjectDisposedException -> ()

let private run root owned cleanup =
    let start = ProcessStartInfo("node", UseShellExecute = false)
    start.WorkingDirectory <- root
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true
    start.ArgumentList.Add(Path.Combine(root, "web/e2e/deployment-qualification.mjs"))
    start.ArgumentList.Add root
    start.ArgumentList.Add owned
    // A broken environment scrub must fail against this owned decoy, never an operator installation.
    start.Environment["CLAIMGRIND_CONFIG_DIR"] <- Path.Combine(owned, "unselected-configuration")
    start.Environment["CLAIMGRIND_UID"] <- "999999"
    start.Environment["CLAIMGRIND_GID"] <- "999999"
    start.Environment["COMPOSE_PROJECT_NAME"] <- "claimgrind-unselected-decoy"

    if cleanup then
        start.ArgumentList.Add "cleanup"

    BoundedProcess.run start None 1_048_576 (if cleanup then 300_000 else 1_500_000)

let private retainFailure owned name (error: exn) =
    match error with
    | :? BoundedProcessFailure as failure ->
        FixtureFiles.write owned (name + ".stdout") failure.StandardOutput |> ignore
        FixtureFiles.write owned (name + ".stderr") failure.StandardError |> ignore
    | _ -> ()

let private protectedRun root owned =
    try
        run root owned false
    with original ->
        reportStage System.Console.Error owned
        retainFailure owned "deployment" original

        try
            let cleanup = run root owned true

            if cleanup.ExitCode <> 0 then
                invalidOp "Owned deployment cleanup did not complete."
        with cleanupFailure ->
            retainFailure owned "cleanup" cleanupFailure
            raise (System.AggregateException(original, cleanupFailure))

        reraise ()

let private freshDeployment () =
    async {
        let root = RepositoryRoot.find ()
        let owned = FixtureFiles.directory ()
        let result = protectedRun root owned
        FixtureFiles.write owned "deployment.stdout" result.StandardOutput |> ignore
        FixtureFiles.write owned "deployment.stderr" result.StandardError |> ignore

        if result.ExitCode <> 0 then
            let cleanup = run root owned true
            FixtureFiles.write owned "cleanup.stderr" cleanup.StandardError |> ignore

            Expect.equal
                cleanup.ExitCode
                0
                ("Owned deployment cleanup must finish; private evidence: " + owned)

        Expect.equal
            result.ExitCode
            0
            ($"Fresh Compose qualification must finish; stage={deploymentStage owned}; place={deploymentPlace owned}; private evidence: {owned}")

        Expect.equal
            (deploymentStage owned)
            "qualified"
            "A real owner login, restart and retained cookie/antiforgery exchange completed"

        Expect.isFalse
            (Directory.Exists(Path.Combine(owned, "unselected-configuration")))
            "Ambient Compose interpolation never selects or creates the owned decoy configuration"

        Directory.Delete(owned, true)
    }

let private stageControls () =
    let owned = FixtureFiles.directory ()

    try
        Expect.equal (deploymentStage owned) "unavailable" "Missing evidence is explicit"

        for stage in stages do
            FixtureFiles.text owned "deployment.progress" (stage + "\n") |> ignore
            Expect.equal (deploymentStage owned) stage "Only known complete stages are reported"

        for value in
            [
                "PRIVATE_MARKER"
                "owner-login\nPRIVATE_MARKER"
                "owner-login\n\n"
                "owner-login"
                "owner-context"
                System.String('x', 33)
            ] do
            FixtureFiles.text owned "deployment.progress" value |> ignore
            Expect.equal (deploymentStage owned) "unknown" "Private or malformed text never escapes"

        Expect.equal (deploymentPlace owned) "unavailable" "A missing place is explicit"
        let place = "deployment-qualification.mjs:432 identity-sign-in.mjs:71"
        FixtureFiles.text owned "deployment.place" (place + "\n") |> ignore
        Expect.equal (deploymentPlace owned) place "Lines of the scripts are reported"

        for value in
            [
                "\n"
                "PRIVATE_MARKER\n"
                place + " PRIVATE_MARKER\n"
                place + "\nPRIVATE_MARKER\n"
                place
                String.replicate 20 (place + " ")
            ] do
            FixtureFiles.text owned "deployment.place" value |> ignore
            Expect.equal (deploymentPlace owned) "unknown" "Nothing else escapes"

        use diagnostics = new StringWriter()
        reportStage diagnostics owned

        Expect.equal
            (diagnostics.ToString())
            ("Fresh Compose failure stage=unknown; place=unknown."
             + System.Environment.NewLine)
            "Only the admitted stage is logged"

        diagnostics.Dispose()
        reportStage diagnostics owned
    finally
        Directory.Delete(owned, true)

[<Tests>]
let tests =
    testList
        "fresh Compose qualification"
        [
            testCase "deployment failure stages are bounded and closed" stageControls
            testSequenced
            <| testCaseAsync
                "fresh Compose owner login and session restart use generated private inputs"
                (freshDeployment ())
        ]
