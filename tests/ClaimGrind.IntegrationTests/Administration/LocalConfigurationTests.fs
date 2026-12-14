module ClaimGrind.IntegrationTests.LocalConfigurationTests

open ClaimGrind.CommandLine

open ClaimGrind.Domain

open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.IO
open System.Diagnostics
open System.Security.Cryptography
open System.Text.Json
open System.Text
open System.Threading.Tasks
open Microsoft.VisualBasic.FileIO
open Expecto
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Server.Administration
open ClaimGrind.HostSecurity

let private configuration directory =
    Path.Combine(directory, "configuration $CLAIMGRIND_QA_PATH # :, \" \\\' end\\")

let private configure directory =
    let tools = Path.Combine(directory, "tools")
    Directory.CreateDirectory tools |> ignore
    let docker = Path.Combine(tools, "docker")
    // Only container ownership handoff is substituted; configuration and OpenSSL run normally.
    File.WriteAllText(
        docker,
        "#!/bin/sh\nwhile [ \"$#\" -gt 0 ]; do\n  if [ \"$1\" = --mount ]; then printf '%s' \"$2\" >\"$CLAIMGRIND_CONFIGURATION_MOUNT\"; fi\n  if [ \"$1\" = --env-file ]; then printf '%s' \"$2\" >\"$CLAIMGRIND_CONFIGURATION_START\"; fi\n  shift\ndone\n"
    )

    File.SetUnixFileMode(
        docker,
        UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
    )

    let root = ClaimGrind.TestSupport.RepositoryRoot.find ()

    let config =
        ProcessStartInfo(
            "bash",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    config.ArgumentList.Add(Path.Combine(root, "deployment/configure-local.sh"))
    config.ArgumentList.Add(configuration directory)
    config.ArgumentList.Add("Authored local owner")
    config.ArgumentList.Add("Etc/UTC")
    config.ArgumentList.Add("7443")
    config.ArgumentList.Add("7444")
    config.Environment["PATH"] <- tools + string Path.PathSeparator + config.Environment["PATH"]
    config.Environment["CLAIMGRIND_CONFIGURATION_MOUNT"] <- Path.Combine(directory, "mount.csv")
    config

let private admittedOwner directory =
    let bootstrap = Path.Combine(configuration directory, "postgres/superuser.password")

    Expect.equal
        (File.GetUnixFileMode bootstrap)
        (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
        "The PostgreSQL bootstrap secret has mode 0600"

    let dataKey = Path.Combine(configuration directory, "data.key")

    Expect.equal
        (File.GetUnixFileMode dataKey)
        (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
        "The data key file has mode 0600"

    Expect.equal (FileInfo(dataKey).Length) 32L "The master key file contains 32 raw bytes"

    Expect.isFalse
        (File.Exists(Path.Combine(configuration directory, "administration/owner.principal")))
        "No deadline-bound principal file is created"

    let environment =
        File.ReadAllText(Path.Combine(configuration directory, "compose.env"))

    Expect.stringContains environment "CLAIMGRIND_OWNER_SUBJECT=" "Public subject is configured"

    Expect.stringContains
        environment
        "CLAIMGRIND_OWNER_NAME=\"Authored local owner\""
        "Authored owner name is configured"

let private literalMount directory =
    use input = new StringReader(File.ReadAllText(Path.Combine(directory, "mount.csv")))
    use fields = new TextFieldParser(input)
    fields.SetDelimiters [| "," |]

    Expect.equal
        (fields.ReadFields() |> nonNull)
        [| "type=bind"; "source=" + configuration directory; "target=/config" |]
        "Docker's CSV mount argument preserves the admitted path"

let private assertDataKeyMounts directory (document: JsonDocument) =
    let services = document.RootElement.GetProperty("services")

    for name in [ "web"; "administration" ] do
        let service = services.GetProperty name
        let target = "/run/claimgrind/data.key"

        let mounted =
            service.GetProperty("volumes").EnumerateArray()
            |> Seq.filter (fun volume -> volume.GetProperty("target").GetString() = target)
            |> Seq.exactlyOne

        Expect.equal
            (mounted.GetProperty("source").GetString()
             |> nonNull
             |> fun path -> path.Replace("$$", "$"))
            (Path.Combine(directory, "data.key"))
            "Web and administration share exactly one host file"

        Expect.isTrue
            (mounted.GetProperty("read_only").GetBoolean())
            "The master key mount is read-only"

        Expect.equal
            (service.GetProperty("environment").GetProperty("CLAIMGRIND_DATA_KEY_FILE").GetString())
            target
            "The configured path matches the mounted path"

let private literalComposePaths directory (document: JsonDocument) =
    let admin =
        document.RootElement.GetProperty("services").GetProperty("administration")

    let mutable entrypoint = Unchecked.defaultof<JsonElement>

    Expect.isTrue
        (not (admin.TryGetProperty("entrypoint", &entrypoint))
         || entrypoint.ValueKind = JsonValueKind.Null)
        "Use the server entrypoint"

    let arguments =
        admin.GetProperty("command").EnumerateArray()
        |> Seq.map (fun value -> value.GetString() |> nonNull)
        |> Seq.toList

    let subjectValue = arguments |> List.item 6

    Expect.sequenceEqual
        arguments
        [
            "initialize"
            "Etc/UTC"
            "--skip-existing"
            "--owner-issuer"
            "https://identity.localhost:7444/realms/claimgrind"
            "--owner-subject"
            subjectValue
            "--owner-name"
            "Authored local owner"
            "--owner-role"
            "CASE_HANDLER"
            "--owner-role"
            "PAYMENT_RECORDER"
            "--owner-role"
            "DATA_STEWARD"
        ]
        "Compose passes explicit arguments without a shell"

    let mutable subject = Guid.Empty

    Expect.isTrue
        (Guid.TryParse(subjectValue, &subject) && subject <> Guid.Empty)
        "Configured subject is the realm identity"

    assertDataKeyMounts (configuration directory) document
    let services = document.RootElement.GetProperty("services")
    let root = ClaimGrind.TestSupport.RepositoryRoot.find ()

    let repositoryBindings =
        Map.ofList
            [
                "/etc/claimgrind-postgres-roles.sh", "deployment/postgres-roles.sh"
                "/etc/claimgrind-postgres-hba.conf", "deployment/postgres-hba.conf"
                "/etc/claimgrind-restore-provider.sql", "db/restore-provider.sql"
                "/docker-entrypoint-initdb.d/witness-roles.sh", "deployment/witness-roles.sh"
                "/etc/claimgrind-witness.sql", "db/witness.sql"
            ]

    for service in services.EnumerateObject() do
        for volume in service.Value.GetProperty("volumes").EnumerateArray() do
            if volume.GetProperty("type").GetString() = "bind" then
                let target = volume.GetProperty("target").GetString() |> nonNull

                let source = volume.GetProperty("source").GetString() |> nonNull

                match Map.tryFind target repositoryBindings with
                | Some path ->
                    Expect.equal
                        source
                        (Path.Combine(root, path))
                        "Compose binds the exact checked-out provider files"
                | None ->
                    Expect.isTrue
                        (source
                            .Replace("$$", "$")
                            .StartsWith(configuration directory + "/", StringComparison.Ordinal))
                        ("Compose rendering preserves each exact configuration path for " + target)

let private docker arguments =
    let start = ProcessStartInfo("docker", UseShellExecute = false)
    start.RedirectStandardOutput <- true
    start.RedirectStandardError <- true

    for name in start.Environment.Keys |> Seq.toArray do
        if
            name.StartsWith("CLAIMGRIND_", StringComparison.Ordinal)
            || name.StartsWith("COMPOSE_", StringComparison.Ordinal)
        then
            start.Environment.Remove name |> ignore

    start.Environment["CLAIMGRIND_QA_PATH"] <- "unexpected-interpolation"

    for argument in arguments do
        start.ArgumentList.Add argument

    Task.Run(fun () ->
        let result = ClaimGrind.TestSupport.BoundedProcess.run start None 1_048_576 60_000

        result.ExitCode,
        Encoding.UTF8.GetString result.StandardOutput,
        Encoding.UTF8.GetString result.StandardError)

let private compose directory file project arguments =
    docker (
        [
            "compose"
            "--project-name"
            project
            "--env-file"
            Path.Combine(configuration directory, "compose.env")
            "--file"
            file
        ]
        @ arguments
    )

let private assertPostgresBaseline (document: JsonDocument) =
    let postgres = document.RootElement.GetProperty("services").GetProperty("postgres")

    let image, initdbArguments =
        ClaimGrind.TestSupport.PostgresBaseline.configuration ()

    Expect.equal (postgres.GetProperty("image").GetString()) image "Pinned PostgreSQL image"

    Expect.equal
        (postgres.GetProperty("environment").GetProperty("POSTGRES_INITDB_ARGS").GetString())
        initdbArguments
        "Pinned PostgreSQL initdb arguments"

let private assertBootstrapSecret (document: JsonDocument) =
    let services = document.RootElement.GetProperty("services")
    let postgres = services.GetProperty("postgres")
    let environment = postgres.GetProperty("environment")

    Expect.equal
        (environment.GetProperty("POSTGRES_USER").GetString())
        "postgres"
        "Bootstrap identity"

    Expect.equal
        (environment.GetProperty("POSTGRES_PASSWORD_FILE").GetString())
        "/etc/claimgrind-postgres/superuser.password"
        "PostgreSQL alone reads the bootstrap secret"

    let binds (service: JsonElement) =
        service.GetProperty("volumes").EnumerateArray()
        |> Seq.filter (fun volume -> volume.GetProperty("type").GetString() = "bind")

    let postgresConfig =
        binds postgres
        |> Seq.find (fun volume ->
            volume.GetProperty("target").GetString() = "/etc/claimgrind-postgres")

    let mountSource (volume: JsonElement) =
        (volume.GetProperty("source").GetString() |> nonNull).Replace("$$", "$")
        |> Path.GetFullPath

    let secret = Path.Combine(mountSource postgresConfig, "superuser.password")

    Expect.isTrue
        (postgresConfig.GetProperty("read_only").GetBoolean())
        "PostgreSQL configuration is read-only"

    for service in services.EnumerateObject() do
        if service.Name <> "postgres" then
            for mount in binds service.Value do
                let relation = Path.GetRelativePath(mountSource mount, secret)

                let outside =
                    relation = ".." || relation.StartsWith("../", StringComparison.Ordinal)

                Expect.isTrue
                    outside
                    $"The {service.Name} service cannot access the bootstrap secret"

let private composePaths directory =
    async {
        let root = ClaimGrind.TestSupport.RepositoryRoot.find ()
        let project = "claimgrind-config-" + Guid.NewGuid().ToString("N")
        let file = Path.Combine(root, "deployment/compose.yaml")

        let! code, output, errors =
            compose directory file project [ "config"; "--format"; "json" ]
            |> Async.AwaitTask

        Expect.equal
            code
            0
            ("Compose admits generated paths without syntax reinterpretation: " + errors)

        use document = JsonDocument.Parse(output)
        literalComposePaths directory document
        assertPostgresBaseline document
        assertBootstrapSecret document

        let production = Path.Combine(root, "deployment/production")

        let! code, output, _ =
            docker
                [
                    "compose"
                    "--project-name"
                    project
                    "--env-file"
                    Path.Combine(production, "production.env.example")
                    "--file"
                    Path.Combine(production, "compose.yaml")
                    "--profile"
                    "administration"
                    "config"
                    "--format"
                    "json"
                ]
            |> Async.AwaitTask

        Expect.equal code 0 "Production Compose renders with example configuration"
        use productionDocument = JsonDocument.Parse output
        assertPostgresBaseline productionDocument
        assertBootstrapSecret productionDocument
        assertDataKeyMounts "/srv/claimgrind/config" productionDocument
    }

let private inspectRoleMount directory file project expected =
    async {
        let! code, output, _ =
            compose directory file project [ "ps"; "--all"; "--quiet"; "postgres" ]
            |> Async.AwaitTask

        Expect.equal code 0 "Only the owned postgres container is selected"
        let identity = output.Trim()

        Expect.isTrue
            (identity.Length = 64 && identity |> Seq.forall Char.IsAsciiHexDigitLower)
            "One owned container identity"

        let! code, output, _ =
            docker [ "inspect"; "--format"; "{{json .Mounts}}"; identity ]
            |> Async.AwaitTask

        Expect.equal code 0 "Owned mount inspection succeeds"
        use document = JsonDocument.Parse output

        let role =
            document.RootElement.EnumerateArray()
            |> Seq.find (fun mount ->
                mount.GetProperty("Destination").GetString() = "/etc/claimgrind-postgres-roles.sh")

        Expect.equal
            (role.GetProperty("Source").GetString())
            expected
            "Docker receives the exact colon-containing checkout path"

        Expect.isFalse
            (role.GetProperty("RW").GetBoolean())
            "The repository role script is read-only"
    }

let private createdMount directory file expected shouldCreate =
    async {
        let project = "claimgrind-mount-" + Guid.NewGuid().ToString("N")
        let mutable original: exn option = None

        try
            let! code, _, errors =
                compose directory file project [ "create"; "--no-build"; "postgres" ]
                |> Async.AwaitTask

            if shouldCreate then
                Expect.equal code 0 "Structured bind creates from a checkout containing a colon"
                do! inspectRoleMount directory file project expected
            else
                Expect.notEqual
                    code
                    0
                    "The short-bind negative control cannot represent the checkout path"

                Expect.isTrue
                    (errors.Contains(
                        "invalid volume specification",
                        StringComparison.OrdinalIgnoreCase
                     )
                     && errors.Contains(expected, StringComparison.Ordinal))
                    "The negative control refuses the intended colon-containing role mount"
        with failure ->
            original <- Some failure

        try
            let! code, _, _ =
                compose directory file project [ "down"; "--volumes"; "--timeout"; "10" ]
                |> Async.AwaitTask

            Expect.equal code 0 "Only the owned project and its volumes are removed"
        with cleanup ->
            match original with
            | Some failure -> raise (AggregateException(failure, cleanup))
            | None -> raise cleanup

        original |> Option.iter raise
    }

let private checkoutMount directory =
    async {
        let root = ClaimGrind.TestSupport.RepositoryRoot.find ()

        let checkout =
            Directory
                .CreateDirectory(Path.Combine(directory, "checkout:colon", "deployment"))
                .FullName

        let role = Path.Combine(checkout, "postgres-roles.sh")
        File.Copy(Path.Combine(root, "deployment/postgres-roles.sh"), role)

        let sql = Directory.CreateDirectory(Path.Combine(checkout, "../db")).FullName

        for file in [ "restore-provider.sql"; "witness.sql" ] do
            File.Copy(Path.Combine(root, "db", file), Path.Combine(sql, file))

        File.Copy(
            Path.Combine(root, "deployment/witness-roles.sh"),
            Path.Combine(checkout, "witness-roles.sh")
        )

        File.Copy(
            Path.Combine(root, "deployment/postgres-hba.conf"),
            Path.Combine(checkout, "postgres-hba.conf")
        )

        let file = Path.Combine(checkout, "compose.yaml")
        File.Copy(Path.Combine(root, "deployment/compose.yaml"), file)
        do! createdMount directory file role true

        let structured =
            """      - type: bind
        source: ./postgres-roles.sh
        target: /etc/claimgrind-postgres-roles.sh
        read_only: true
        bind:
          create_host_path: false"""

        let source = File.ReadAllText file

        Expect.isTrue
            (source.Contains(structured, StringComparison.Ordinal))
            "The negative control replaces the production role bind"

        let negative = Path.Combine(checkout, "compose.short-bind.yaml")

        File.WriteAllText(
            negative,
            source.Replace(
                structured,
                "      - ./postgres-roles.sh:/etc/claimgrind-postgres-roles.sh:ro",
                StringComparison.Ordinal
            )
        )

        do! createdMount directory negative role false
    }

let private lineBreaks directory =
    async {
        for character in [ '\r'; '\n' ] do
            let target = Path.Combine(directory, "refused" + string character)
            let start = configure directory
            start.ArgumentList[1] <- target
            let! code, _, _ = AdministrationProcess.execute start |> Async.AwaitTask
            Expect.equal code 2 "Line breaks refuse before producing configuration"
            Expect.isFalse (Directory.Exists target) "A refused path is untouched"
    }

let private printedStart directory (output: string) =
    async {
        let prefix = "Start in Bash: "

        let command =
            output.Split '\n'
            |> Array.find (fun line -> line.StartsWith(prefix, StringComparison.Ordinal))
            |> fun line -> line.Substring prefix.Length

        let start = ProcessStartInfo("bash", UseShellExecute = false)
        start.RedirectStandardOutput <- true
        start.RedirectStandardError <- true
        start.ArgumentList.Add "-c"
        start.ArgumentList.Add command

        start.Environment["PATH"] <-
            Path.Combine(directory, "tools") + ":" + start.Environment["PATH"]

        let captured = Path.Combine(directory, "start-path")
        start.Environment["CLAIMGRIND_CONFIGURATION_START"] <- captured
        let! code, _, _ = AdministrationProcess.execute start |> Async.AwaitTask
        Expect.equal code 0 "The printed Bash command executes with its literal path"

        Expect.equal
            (File.ReadAllText captured)
            (Path.Combine(configuration directory, "compose.env"))
            "Shell syntax in the admitted path cannot alter the printed command's arguments"
    }

let private producerRoundtrip () =
    async {
        let directory =
            Directory.CreateTempSubdirectory("claimgrind-local-config-").FullName

        try
            let! code, output, _ =
                AdministrationProcess.execute (configure directory) |> Async.AwaitTask

            Expect.equal
                code
                0
                "Fresh configuration producer succeeds without disclosing its inputs"

            admittedOwner directory
            literalMount directory
            do! composePaths directory
            do! checkoutMount directory
            do! printedStart directory output
            do! lineBreaks directory
        finally
            Directory.Delete(directory, true)
    }

[<Tests>]
let tests =
    testCaseAsync
        "local configuration producer emits an admitted owner input"
        (producerRoundtrip ())
