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

    let ledgerKey = Path.Combine(configuration directory, "ledger.key")

    Expect.equal
        (File.GetUnixFileMode ledgerKey)
        (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
        "The ledger key file has mode 0600"

    match ClaimGrind.Application.LedgerSigningKey.admit (File.ReadAllText ledgerKey) with
    | Some key -> (key :> IDisposable).Dispose()
    | None -> failtest "The generated ledger key is a P-256 private key the host admits"

    Expect.isFalse
        (File.Exists(Path.Combine(configuration directory, "administration/owner.principal")))
        "No deadline-bound principal file is created"

    // The schema owner cannot log in; administration has its own password and client certificate.
    Expect.isFalse
        (File.Exists(Path.Combine(configuration directory, "postgres/owner.password")))
        "No schema owner password is generated"

    let administration name =
        Path.Combine(configuration directory, "administration", name)

    Expect.isFalse
        (File.Exists(Path.Combine(configuration directory, "witness/owner.password")))
        "No witness owner password is generated"

    for connection, role, certificate in
        [
            "admin.connection", "claimgrind_admin", "admin"
            "witness.connection", "claimgrind_witness_admin", "witness-admin"
        ] do
        let text = File.ReadAllText(administration connection)

        for fragment in
            [
                $"Username={role};"
                "SSL Mode=VerifyFull;"
                $"SSL Certificate=/etc/claimgrind/{certificate}.pem;"
                $"SSL Key=/etc/claimgrind/{certificate}.key"
            ] do
            Expect.stringContains text fragment $"{connection} presents its own certificate"

        Expect.equal
            (File.GetUnixFileMode(administration $"{certificate}.key"))
            (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
            $"The {role} client key has mode 0600"

    // Every generated database connection passes the remote transport rule: verified TLS with
    // channel binding required.
    for connection in
        [
            "administration/admin.connection"
            "administration/witness.connection"
            "writer/runtime.connection"
            "writer/auditor.connection"
            "writer/witness.connection"
        ] do
        let text = File.ReadAllText(Path.Combine(configuration directory, connection))

        ClaimGrind.Application.Storage.InstallationCheck.transport (
            Npgsql.NpgsqlConnectionStringBuilder text
        )

    // Each service directory is listable only by the one user it is handed to.
    for service in
        [
            "postgres"
            "witness"
            "identity"
            "identity-import"
            "identity-db"
            "writer"
            "front"
            "administration"
        ] do
        Expect.equal
            (File.GetUnixFileMode(Path.Combine(configuration directory, service)))
            (UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
            $"{service} has mode 0700"

    Expect.equal
        (File.GetUnixFileMode(Path.Combine(configuration directory, "ca.pem")))
        (UnixFileMode.UserRead
         ||| UnixFileMode.UserWrite
         ||| UnixFileMode.GroupRead
         ||| UnixFileMode.OtherRead)
        "The public trust root has mode 0644"

    // Keycloak reads its database login from a private file and reaches its own PostgreSQL only
    // with verified TLS and channel binding.
    let keycloak = Path.Combine(configuration directory, "identity/keycloak.conf")

    Expect.equal
        (File.GetUnixFileMode keycloak)
        (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
        "The identity database login file has mode 0600"

    Expect.stringContains
        (File.ReadAllText keycloak)
        "?sslmode=verify-full&sslrootcert=/etc/claimgrind-identity/ca.pem&channelBinding=require"
        "Keycloak verifies and binds its database connection"

    // Keycloak's import ignores a credential's temporary mark, so the owner's required actions
    // alone have the generated password replaced and TOTP enrolled at the first sign-in.
    use realm =
        JsonDocument.Parse(
            File.ReadAllText(
                Path.Combine(configuration directory, "identity-import/claimgrind.json")
            )
        )

    let owner = realm.RootElement.GetProperty("users")[0]

    Expect.equal
        [
            for action in owner.GetProperty("requiredActions").EnumerateArray() ->
                action.GetString()
        ]
        [ "UPDATE_PASSWORD"; "CONFIGURE_TOTP" ]
        "The owner replaces the generated password and enrols TOTP"

    for client in realm.RootElement.GetProperty("clients").EnumerateArray() do
        let name = client.GetProperty("clientId").GetString() |> nonNull

        if name <> "claimgrind-service" then
            let scopes (kind: string) =
                [
                    for scope in client.GetProperty(kind).EnumerateArray() ->
                        scope.GetString() |> nonNull
                ]

            Expect.isEmpty
                (scopes "optionalClientScopes")
                $"{name} offers no scope on request, offline_access included"

            // auth_time and sub come from the basic scope.
            Expect.contains (scopes "defaultClientScopes") "basic" $"{name} keeps the basic scope"

            Expect.isFalse
                (List.contains "offline_access" (scopes "defaultClientScopes"))
                $"{name} never gets offline tokens"

    // A new sign-in renews the older tokens of its provider session, so that session must not
    // outlast a sign-in.
    Expect.equal
        (realm.RootElement.GetProperty("ssoSessionMaxLifespan").GetInt32())
        (int ClaimGrind.Application.SignInLifetime.maximum.TotalSeconds)
        "The provider's session ends when ClaimGrind stops honouring a sign-in"

    Expect.stringContains
        (realm.RootElement.GetProperty("passwordPolicy").GetString() |> nonNull)
        "length(15)"
        "The realm requires long passwords"

    use clientCa =
        Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(
            File.ReadAllText(Path.Combine(configuration directory, "postgres/client-ca.pem"))
        )

    Expect.equal
        (File.ReadAllText(Path.Combine(configuration directory, "witness/client-ca.pem")))
        (File.ReadAllText(Path.Combine(configuration directory, "postgres/client-ca.pem")))
        "The register and the witness trust the same administration client CA"

    for name, role in
        [
            "admin.pem", "claimgrind_admin"
            "witness-admin.pem", "claimgrind_witness_admin"
        ] do
        use certificate =
            Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(
                File.ReadAllText(administration name)
            )

        Expect.equal
            (certificate.GetNameInfo(
                Security.Cryptography.X509Certificates.X509NameType.SimpleName,
                false
            ))
            role
            "The client certificate names its administration role"

        Expect.equal certificate.Issuer clientCa.Subject "The administration client CA issued it"

    Expect.notEqual
        clientCa.Subject
        (Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(
            File.ReadAllText(Path.Combine(configuration directory, "ca.pem"))
        ))
            .Subject
        "Client authentication has its own CA, separate from the server trust root"

    for discarded in
        [
            "ca.key"
            "client-ca.key"
            "administration/admin.csr"
            "administration/witness-admin.csr"
        ] do
        Expect.isFalse
            (File.Exists(Path.Combine(configuration directory, discarded)))
            $"{discarded} is discarded"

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

/// The internet-facing front runs as its own user and mounts only its certificate directory and
/// the writer socket; its settings name no secret.
let private assertFront (services: JsonElement) =
    let front = services.GetProperty "web"
    let writer = services.GetProperty "writer"

    Expect.notEqual
        (front.GetProperty("user").GetString())
        (writer.GetProperty("user").GetString())
        "The front and the writer run as different users"

    let targets =
        front.GetProperty("volumes").EnumerateArray()
        |> Seq.map (fun volume -> volume.GetProperty("target").GetString() |> nonNull)
        |> Set.ofSeq

    Expect.equal
        targets
        (set [ "/etc/claimgrind/front"; "/run/claimgrind-writer" ])
        "The front mounts only its certificate directory and the writer socket"

    let mutable environment = Unchecked.defaultof<JsonElement>

    let names =
        if front.TryGetProperty("environment", &environment) then
            environment.EnumerateObject() |> Seq.map _.Name |> Set.ofSeq
        else
            Set.empty

    for secret in
        [
            "CLAIMGRIND_CONNECTION_FILE"
            "CLAIMGRIND_WITNESS_CONNECTION_FILE"
            "CLAIMGRIND_DATA_KEY_FILE"
            "CLAIMGRIND_LEDGER_KEY_FILE"
            "CLAIMGRIND_WEB_KEY_RING_DIRECTORY"
            "CLAIMGRIND_OIDC_CLIENT_SECRET_FILE"
            "CLAIMGRIND_OIDC_WEB_APPROVAL_CLIENT_SECRET_FILE"
        ] do
        Expect.isFalse (names.Contains secret) $"The front is not given {secret}"

/// The front's listener gives it no route out: Linux engines publish its port without masquerading
/// its outbound traffic.
let private assertFrontNetworks expected (document: JsonDocument) =
    let front = document.RootElement.GetProperty("services").GetProperty("web")

    let networks =
        front.GetProperty("networks").EnumerateObject() |> Seq.map _.Name |> Set.ofSeq

    Expect.equal networks expected "The front reaches no other network"

    let edge = document.RootElement.GetProperty("networks").GetProperty("edge")
    let mutable internal' = Unchecked.defaultof<JsonElement>

    Expect.isFalse
        (edge.TryGetProperty("internal", &internal') && internal'.GetBoolean())
        "An internal network would publish no port"

    Expect.equal
        (edge
            .GetProperty("driver_opts")
            .GetProperty("com.docker.network.bridge.enable_ip_masquerade")
            .GetString())
        ("false": string | null)
        "The front's network masquerades no outbound traffic"

/// Only the evaluation's identity provider reaches its front from inside, to report sign-outs.
let private assertEvaluationFront (document: JsonDocument) =
    assertFrontNetworks (set [ "edge"; "sign-out" ]) document

    let onSignOut =
        document.RootElement.GetProperty("services").EnumerateObject()
        |> Seq.filter (fun service ->
            match service.Value.TryGetProperty "networks" with
            | true, networks -> networks.TryGetProperty("sign-out") |> fst
            | false, _ -> false)
        |> Seq.map _.Name
        |> Set.ofSeq

    Expect.equal onSignOut (set [ "identity"; "web" ]) "Only the provider meets the front there"

    Expect.isTrue
        (document.RootElement
            .GetProperty("networks")
            .GetProperty("sign-out")
            .GetProperty("internal")
            .GetBoolean())
        "The network for the provider's sign-outs has no route out"

let private assertDataKeyMounts directory (document: JsonDocument) =
    let services = document.RootElement.GetProperty("services")

    for name, file, setting in
        [
            for service in [ "writer"; "administration" ] do
                service, "data.key", "CLAIMGRIND_DATA_KEY_FILE"
                service, "ledger.key", "CLAIMGRIND_LEDGER_KEY_FILE"
        ] do
        let service = services.GetProperty name
        let target = "/run/claimgrind/" + file

        let mounted =
            service.GetProperty("volumes").EnumerateArray()
            |> Seq.filter (fun volume -> volume.GetProperty("target").GetString() = target)
            |> Seq.exactlyOne

        Expect.equal
            (mounted.GetProperty("source").GetString()
             |> nonNull
             |> fun path -> path.Replace("$$", "$"))
            (Path.Combine(directory, file))
            "The writer and administration share exactly one host file"

        Expect.isTrue (mounted.GetProperty("read_only").GetBoolean()) "The key mount is read-only"

        Expect.equal
            (service.GetProperty("environment").GetProperty(setting).GetString())
            target
            "The configured path matches the mounted path"

    assertFront services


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
    assertEvaluationFront document
    let services = document.RootElement.GetProperty("services")
    let root = ClaimGrind.TestSupport.RepositoryRoot.find ()

    let repositoryBindings =
        Map.ofList
            [
                "/etc/claimgrind-postgres-roles.sh", "deployment/postgres-roles.sh"
                "/etc/claimgrind-postgres-hba.conf", "deployment/postgres-hba.conf"
                "/etc/claimgrind-restore-provider.sql", "db/restore-provider.sql"
                "/etc/claimgrind-baseline.sql", "db/baseline.sql"
                "/docker-entrypoint-initdb.d/witness-roles.sh", "deployment/witness-roles.sh"
                "/etc/claimgrind-witness.sql", "db/witness.sql"
                "/etc/claimgrind-witness-hba.conf", "deployment/witness-hba.conf"
                "/docker-entrypoint-initdb.d/identity-db-roles.sh",
                "deployment/identity-db-roles.sh"
                "/etc/claimgrind-identity-db-hba.conf", "deployment/identity-db-hba.conf"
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

/// The realm reaches Keycloak only through the one-shot import; databases count as healthy only once
/// their real server answers on TCP; the writer starts after the witness.
let private assertStartOrder (services: JsonElement) =
    let condition (service: string) (dependency: string) =
        match services.GetProperty(service).GetProperty("depends_on").TryGetProperty dependency with
        | true, entry -> entry.GetProperty("condition").GetString()
        | _ -> null

    let strings (element: JsonElement) =
        element.EnumerateArray()
        |> Seq.map (fun item -> item.GetString() |> nonNull)
        |> List.ofSeq

    let volumes (service: string) =
        services.GetProperty(service).GetProperty("volumes").EnumerateArray()
        |> List.ofSeq

    let source (volume: JsonElement) =
        match volume.TryGetProperty "source" with
        | true, value ->
            Path.GetFileName(value.GetString() |> nonNull |> Path.TrimEndingDirectorySeparator)
        | _ -> ""

    Expect.equal
        (condition "writer" "witness")
        "service_healthy"
        "The writer waits for a healthy witness"

    Expect.equal
        (condition "identity" "identity-import")
        "service_completed_successfully"
        "Keycloak starts only after the realm import succeeded"

    let identity = services.GetProperty "identity"

    Expect.isFalse
        (strings (identity.GetProperty "command")
         |> List.exists (fun argument -> argument.Contains("import", StringComparison.Ordinal)))
        "Keycloak never imports a realm at startup"

    for volume in volumes "identity" do
        Expect.notEqual
            (source volume)
            "identity-import"
            "Keycloak does not mount the import directory"

        Expect.notEqual
            (volume.GetProperty("target").GetString())
            "/opt/keycloak/data/import"
            "Keycloak has no import directory"

    let importer = services.GetProperty "identity-import"

    Expect.equal
        (importer.GetProperty("user").GetString())
        "1000"
        "The import runs as the realm file's owner"

    Expect.equal (importer.GetProperty("restart").GetString()) "no" "The import runs once per start"

    let writable =
        volumes "identity-import"
        |> List.filter (fun volume ->
            match volume.TryGetProperty "read_only" with
            | true, value -> not (value.GetBoolean())
            | _ -> true)
        |> List.map source

    Expect.equal writable [ "identity-import" ] "The import may delete only its own file"

    for service, database in [ "witness", "witness"; "identity-db", "keycloak" ] do
        Expect.equal
            (strings (services.GetProperty(service).GetProperty("healthcheck").GetProperty "test"))
            [ "CMD"; "pg_isready"; "-h"; "127.0.0.1"; "-U"; "postgres"; "-d"; database ]
            $"{service} is healthy only once its server answers on TCP"

/// The writer's socket directory is a memory file system that only the writer's user may change; the
/// front passes through it read-only, and the writer admits exactly the front's user and group.
let private assertSocketVolume (document: JsonDocument) =
    let services = document.RootElement.GetProperty "services"
    let writer = services.GetProperty "writer"
    let front = services.GetProperty "web"

    let account (service: JsonElement) =
        match (service.GetProperty("user").GetString() |> nonNull).Split ':' with
        | [| user; group |] -> user, group
        | _ -> failtest "Services run as an explicit user and group"

    let writerUser, writerGroup = account writer
    let frontUser, frontGroup = account front
    let environment = writer.GetProperty "environment"

    Expect.equal
        (environment.GetProperty("CLAIMGRIND_WRITER_PEER_UID").GetString(),
         environment.GetProperty("CLAIMGRIND_WRITER_PEER_GID").GetString())
        (frontUser, frontGroup)
        "The writer admits exactly the front's user and group"

    let options =
        document.RootElement
            .GetProperty("volumes")
            .GetProperty("writer-socket")
            .GetProperty("driver_opts")

    Expect.equal
        (options.GetProperty("type").GetString())
        "tmpfs"
        "The socket directory is in memory"

    Expect.equal
        (options.GetProperty("o").GetString() |> nonNull |> _.Split(',') |> Array.take 3)
        [| $"uid={writerUser}"; $"gid={writerGroup}"; "mode=0711" |]
        "Only the writer may change the socket directory"

    let socketMount (service: JsonElement) =
        service.GetProperty("volumes").EnumerateArray()
        |> Seq.find (fun volume ->
            volume.GetProperty("target").GetString() = "/run/claimgrind-writer")

    for service, readOnly in [ writer, false; front, true ] do
        let mount = socketMount service

        Expect.equal
            (mount.GetProperty("source").GetString())
            "writer-socket"
            "The shared socket volume"

        Expect.isTrue
            (mount.GetProperty("volume").GetProperty("nocopy").GetBoolean())
            "The image's directory is not copied over the writer's"

        let mounted =
            match mount.TryGetProperty "read_only" with
            | true, value -> value.GetBoolean()
            | _ -> false

        Expect.equal mounted readOnly "Only the writer mounts the socket directory writable"

/// The server's services hold case data in plaintext in process memory, so none may write a .NET
/// crash dump or a core file, or open the diagnostics socket through which a dump can be requested, whatever an operator's environment file sets. Compose's JSON omits
/// a zero limit, so `core` must be present with no non-zero soft or hard limit.
let private assertNoDumps (document: JsonDocument) =
    let services = document.RootElement.GetProperty("services")

    for service in [ "administration"; "writer"; "web" ] do
        let definition = services.GetProperty(service)

        Expect.equal
            (definition
                .GetProperty("environment")
                .GetProperty("DOTNET_DbgEnableMiniDump")
                .GetString())
            "0"
            $"{service} disables .NET crash dumps"

        Expect.equal
            (definition
                .GetProperty("environment")
                .GetProperty("DOTNET_EnableDiagnostics")
                .GetString())
            "0"
            $"{service} disables the diagnostics socket"

        let mutable core = Unchecked.defaultof<JsonElement>

        Expect.isTrue
            (definition.GetProperty("ulimits").TryGetProperty("core", &core))
            $"{service} sets a core file limit"

        for limit in [ "soft"; "hard" ] do
            let mutable value = Unchecked.defaultof<JsonElement>

            if core.ValueKind = JsonValueKind.Object && core.TryGetProperty(limit, &value) then
                Expect.equal (value.GetInt64()) 0L $"{service} allows no {limit} core file"
            else
                Expect.isTrue
                    (core.ValueKind = JsonValueKind.Object
                     || (core.ValueKind = JsonValueKind.Number && core.GetInt64() = 0L))
                    $"{service} allows no core file"

/// The services whose container log can grow without bound. The driver must be named, because an
/// inherited one may ignore the options or never rotate.
let private servicesWithUnboundedLogs (document: JsonDocument) =
    let bounded (definition: JsonElement) =
        match definition.TryGetProperty "logging" with
        | true, logging ->
            match logging.TryGetProperty "driver", logging.TryGetProperty "options" with
            | (true, driver), (true, options) ->
                driver.GetString() = "json-file"
                && fst (options.TryGetProperty "max-size")
                && fst (options.TryGetProperty "max-file")
            | _ -> false
        | _ -> false

    [
        for service in document.RootElement.GetProperty("services").EnumerateObject() do
            if not (bounded service.Value) then
                service.Name
    ]

let private refusesUnboundedLogs () =
    let service name logging = $"\"{name}\":{{{logging}}}"

    let services =
        String.concat
            ","
            [
                service
                    "bounded"
                    "\"logging\":{\"driver\":\"json-file\",\"options\":{\"max-size\":\"10m\",\"max-file\":\"5\"}}"
                service "silent" ""
                service
                    "inherited"
                    "\"logging\":{\"options\":{\"max-size\":\"10m\",\"max-file\":\"5\"}}"
                service "unlimited" "\"logging\":{\"driver\":\"json-file\"}"
                service
                    "one-file"
                    "\"logging\":{\"driver\":\"json-file\",\"options\":{\"max-file\":\"5\"}}"
            ]

    use document = JsonDocument.Parse("{\"services\":{" + services + "}}")

    Expect.equal
        (servicesWithUnboundedLogs document)
        [ "silent"; "inherited"; "unlimited"; "one-file" ]
        "Only the service with a named driver and both limits is bounded"

/// The databases that accept another key exchange than they should. ClaimGrind's own accept the hybrid
/// post-quantum one alone. Keycloak has no hybrid group, so its database also accepts the classical one.
let private databasesWithOtherExchange (document: JsonDocument) =
    [
        for service in document.RootElement.GetProperty("services").EnumerateObject() do
            match service.Value.TryGetProperty "command" with
            | true, command when command.ValueKind = JsonValueKind.Array ->
                let arguments =
                    [ for argument in command.EnumerateArray() -> nonNull (argument.GetString()) ]

                let expected =
                    if service.Name = "identity-db" then
                        "ssl_groups=X25519MLKEM768:X25519"
                    else
                        "ssl_groups=X25519MLKEM768"

                let groups = arguments |> List.filter _.StartsWith("ssl_groups=")

                if List.tryHead arguments = Some "postgres" && groups <> [ expected ] then
                    service.Name
            | _ -> ()
    ]

let private refusesOtherExchange () =
    use document =
        JsonDocument.Parse
            """{"services":{
                "hybrid":{"command":["postgres","-c","ssl_groups=X25519MLKEM768"]},
                "identity-db":{"command":["postgres","-c","ssl_groups=X25519MLKEM768:X25519"]},
                "default":{"command":["postgres","-c","ssl=on"]},
                "classical":{"command":["postgres","-c","ssl_groups=X25519"]},
                "fallback":{"command":["postgres","-c","ssl_groups=X25519MLKEM768:X25519"]},
                "later":{"command":["postgres","-c","ssl_groups=X25519MLKEM768","-c","ssl_groups=X25519"]},
                "server":{"command":["serve"]},
                "image":{"command":null}}}"""

    Expect.equal
        (databasesWithOtherExchange document)
        [ "default"; "classical"; "fallback"; "later" ]
        "A database that accepts a classical key exchange is named"

/// Administration connects to the two databases only and offers them the hybrid exchange alone. The
/// writer also calls the identity provider and the mail server, which may not have it.
let private assertHybridClients (document: JsonDocument) =
    let configuration (service: string) =
        match
            document.RootElement
                .GetProperty("services")
                .GetProperty(service)
                .GetProperty("environment")
                .TryGetProperty
                "OPENSSL_CONF"
        with
        | true, value -> Some(nonNull (value.GetString()))
        | _ -> None

    Expect.equal
        (configuration "administration")
        (Some "/app/database-clients.cnf")
        "Administration offers the hybrid key exchange alone"

    Expect.isNone (configuration "writer") "The writer keeps the key exchanges of its other servers"

let private composePaths directory =
    async {
        let root = ClaimGrind.TestSupport.RepositoryRoot.find ()
        let project = "claimgrind-config-" + Guid.NewGuid().ToString("N")
        let file = Path.Combine(root, "deployment/compose.yaml")

        let! code, output, errors =
            compose
                directory
                file
                project
                [ "--profile"; "administration"; "config"; "--format"; "json" ]
            |> Async.AwaitTask

        Expect.equal
            code
            0
            ("Compose admits generated paths without syntax reinterpretation: " + errors)

        use document = JsonDocument.Parse(output)
        literalComposePaths directory document
        assertPostgresBaseline document
        assertBootstrapSecret document
        assertNoDumps document

        Expect.isEmpty
            (databasesWithOtherExchange document)
            "ClaimGrind's databases accept the hybrid key exchange alone"

        assertHybridClients document

        Expect.isEmpty
            (servicesWithUnboundedLogs document)
            "Every evaluation service bounds its log"

        // `up` without a profile never reaches the administration login or waits on it.
        let! code, output, errors =
            compose directory file project [ "config"; "--format"; "json" ]
            |> Async.AwaitTask

        Expect.equal code 0 ("The default evaluation stack renders: " + errors)
        use serving = JsonDocument.Parse(output)
        let services = serving.RootElement.GetProperty("services")
        let mutable ignored = Unchecked.defaultof<JsonElement>

        Expect.isFalse
            (services.TryGetProperty("administration", &ignored))
            "The default stack excludes administration"

        for service in [ "writer"; "web" ] do
            Expect.isFalse
                (services
                    .GetProperty(service)
                    .GetProperty("depends_on")
                    .TryGetProperty("administration", &ignored))
                $"{service} does not wait on administration"

        assertFront services
        assertEvaluationFront serving
        assertStartOrder services
        assertSocketVolume serving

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
        assertNoDumps productionDocument

        Expect.isEmpty
            (databasesWithOtherExchange productionDocument)
            "ClaimGrind's databases accept the hybrid key exchange alone"

        assertHybridClients productionDocument

        for service in productionDocument.RootElement.GetProperty("services").EnumerateObject() do
            Expect.isFalse
                (fst (service.Value.TryGetProperty "logging"))
                $"{service.Name} leaves the logging driver to the operator"

        assertDataKeyMounts "/srv/claimgrind/config" productionDocument
        assertFrontNetworks (set [ "edge" ]) productionDocument
        assertSocketVolume productionDocument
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

        for file in [ "restore-provider.sql"; "baseline.sql"; "witness.sql" ] do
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
        let lines = output.Split '\n'

        let printed (prefix: string) =
            lines
            |> Array.findIndex (fun line -> line.StartsWith(prefix, StringComparison.Ordinal))
            |> fun index -> index, lines[index].Substring prefix.Length

        // The documented sequence: build and initialize through the named service, then start.
        let initializeAt, initialize = printed "Initialize in Bash: "
        let startAt, command = printed "Start in Bash: "
        Expect.isLessThan initializeAt startAt "Initialization is printed before the start"

        Expect.isTrue
            (initialize.EndsWith(" run --build --rm administration", StringComparison.Ordinal))
            "Initialization builds and runs the administration service once"

        Expect.isTrue (command.EndsWith(" up -d", StringComparison.Ordinal)) "The start only starts"

        Expect.equal
            (initialize.Substring(0, initialize.Length - " run --build --rm administration".Length))
            (command.Substring(0, command.Length - " up -d".Length))
            "Both commands name the same configuration"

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

/// The streaming credential is written for two readers that each own their copy: the front its
/// key and the edge its header file. The script prints both hand-overs and refuses a privileged or
/// shared front account.
let private correlationOwnership () =
    async {
        let directory = Directory.CreateTempSubdirectory("claimgrind-correlation-").FullName

        let script =
            Path.Combine(
                ClaimGrind.TestSupport.RepositoryRoot.find (),
                "deployment/streaming/configure-correlation.sh"
            )

        let run target (frontUid: string) =
            let start = ProcessStartInfo("bash", UseShellExecute = false)
            start.RedirectStandardOutput <- true
            start.RedirectStandardError <- true
            start.ArgumentList.Add script
            start.ArgumentList.Add target
            start.ArgumentList.Add frontUid
            AdministrationProcess.execute start |> Async.AwaitTask

        try
            let target = Path.Combine(directory, "edge credential")
            let! code, output, _ = run target "64980"
            Expect.equal code 0 "The credential is generated"

            for file in [ "edge.key"; "headers.conf" ] do
                Expect.equal
                    (File.GetUnixFileMode(Path.Combine(target, file)))
                    (UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                    $"{file} has mode 0600"

            let quoted file =
                Path.Combine(target, file).Replace(" ", "\\ ")

            let key = quoted "edge.key"
            let headers = quoted "headers.conf"

            Expect.equal
                (output.Trim())
                $"As root, give the front its key and the edge its header file: chown 64980 {key} && chown 101:101 {headers}"
                "The front's account receives the key and the edge's the header file"

            for refused in [ "0"; "101"; "front"; "-1"; "4294967295" ] do
                let refusedTarget = Path.Combine(directory, "refused " + refused)
                let! code, _, _ = run refusedTarget refused
                Expect.equal code 2 $"Front account {refused} is refused"
                Expect.isFalse (Directory.Exists refusedTarget) "A refused account writes nothing"
        finally
            Directory.Delete(directory, true)
    }

[<Tests>]
let tests =
    testList
        "local configuration"
        [
            testCaseAsync
                "local configuration producer emits an admitted owner input"
                (producerRoundtrip ())
            testCase "a service without a log limit is found" refusesUnboundedLogs
            testCase
                "a database that accepts a classical key exchange is found"
                refusesOtherExchange
            testCaseAsync
                "streaming correlation credential belongs to its readers"
                (correlationOwnership ())
        ]
