namespace ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Domain

open System
open System.Net
open System.Security.Authentication
open Npgsql
open ClaimGrind.Application

exception internal InstallationRefusal of RuntimeOpenFault

module BusinessCalendar =
    let internal civilTime (zone: TimeZoneInfo) : BusinessTime.Zone =
        {
            OffsetAt = fun instant -> zone.GetUtcOffset instant
            WallOffsets =
                fun wall ->
                    if zone.IsAmbiguousTime wall then
                        zone.GetAmbiguousTimeOffsets wall
                    else
                        [| zone.GetUtcOffset wall |]
        }

    let internal calendar timeZone rules =
        { new IBusinessCalendar with
            member _.TimeZoneId = timeZone
            member _.CivilTime = rules
            member _.DateAt instant = BusinessTime.dateAt rules instant
        }

    let resolve timeZone =
        calendar timeZone (TimeZoneInfo.FindSystemTimeZoneById timeZone |> civilTime)

module internal InstallationCheck =
    /// Database traffic uses TLS 1.3, whatever older version the server also accepts. GSS encryption
    /// is never negotiated, so hosts neither need nor probe the system GSSAPI library.
    let dataSource (connectionString: string) =
        let settings = NpgsqlConnectionStringBuilder connectionString
        settings.GssEncryptionMode <- GssEncryptionMode.Disable

        NpgsqlDataSourceBuilder(settings.ConnectionString)
            .UseSslClientAuthenticationOptionsCallback(fun options ->
                options.EnabledSslProtocols <- SslProtocols.Tls13)
            .Build()

    /// Whether the server and this client could not agree on TLS: the certificate, the TLS version or
    /// the key exchange. Trying again does not help, unlike a connection that was lost.
    let handshakeRefused (error: exn) =
        match error with
        | :? NpgsqlException as provider -> provider.InnerException :? AuthenticationException
        | _ -> false

    /// How long an owner command waits for the server to act on its cancellation.
    let ownerCancellation = TimeSpan.FromMilliseconds 500.

    /// An owner command's connections. The provider cancels a command by connecting again and
    /// waits for the server's answer after that, so the owner process bounds the wait itself.
    let ownerSource (connectionString: string) =
        let settings = NpgsqlConnectionStringBuilder connectionString
        settings.CancellationTimeout <- int ownerCancellation.TotalMilliseconds
        dataSource settings.ConnectionString

    let requestOpenBudget = TimeSpan.FromSeconds 3.
    let requestCommandBudget = TimeSpan.FromSeconds 10.

    /// Bounds every wait of a request on the register, whatever the connection string says. On a
    /// path that delivers nothing only the provider's own timeouts end a wait: it ignores
    /// cancellation while it connects, and cancels a command by connecting again.
    let requestSource (connectionString: string) =
        let settings = NpgsqlConnectionStringBuilder connectionString
        settings.Timeout <- int requestOpenBudget.TotalSeconds
        settings.CommandTimeout <- int requestCommandBudget.TotalSeconds
        settings.CancellationTimeout <- 500
        dataSource settings.ConnectionString

    let transport (settings: NpgsqlConnectionStringBuilder) =
        let loopback (host: string) =
            match IPAddress.TryParse host with
            | true, address -> IPAddress.IsLoopback(nonNull address)
            | _ -> String.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)

        // A remote login verifies the server's name and binds SCRAM to that TLS channel, so a
        // relay holding another certificate from the same CA cannot pass the login through.
        if (nonNull settings.Host).Split(',') |> Array.exists (loopback >> not) then
            if
                settings.SslMode <> SslMode.VerifyFull
                || settings.ChannelBinding <> ChannelBinding.Require
            then
                raise (InstallationRefusal RuntimeOpenFault.InvalidTransport)

    let private role connection token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT r.rolsuper OR pg_has_role(r.oid,n.nspowner,'USAGE') OR pg_has_role(r.oid,n.nspowner,'SET') FROM pg_roles r CROSS JOIN pg_namespace n WHERE r.rolname=current_user AND n.nspname='claimgrind'"
                    [||]
                    token

            if rows.IsEmpty then
                raise (InstallationRefusal RuntimeOpenFault.SchemaMismatch)

            if rows.Length <> 1 || DatabaseSession.value<bool> 0 rows.Head then
                raise (InstallationRefusal RuntimeOpenFault.UnsafeRole)
        }

    let private head connection token =
        task {
            let! rows =
                DatabaseSession.rows
                    connection
                    "SELECT h.sequence,h.entry_hash,l.sequence,l.entry_hash FROM claimgrind.ledger_head h LEFT JOIN LATERAL (SELECT sequence,entry_hash FROM claimgrind.ledger ORDER BY sequence DESC LIMIT 1) l ON true"
                    [||]
                    token

            match rows with
            | [ row ] ->
                let last = DatabaseSession.optional<int64> 2 row |> Option.defaultValue 0L

                let hash =
                    DatabaseSession.optional<byte array> 3 row
                    |> Option.defaultValue (Array.zeroCreate 32)

                if
                    DatabaseSession.value<int64> 0 row <> last
                    || DatabaseSession.value<byte array> 1 row <> hash
                then
                    raise (InstallationRefusal RuntimeOpenFault.HeadMismatch)
            | _ -> raise (InstallationRefusal RuntimeOpenFault.HeadMismatch)
        }

    let openRuntimeWithCalendar (source: NpgsqlDataSource) masterKey token =
        task {
            transport (NpgsqlConnectionStringBuilder source.ConnectionString)

            return!
                DatabaseSession.read source token (fun connection ->
                    task {
                        do! DatabaseProfile.require connection token

                        do! role connection token
                        let! installation, zone = Baseline.requireWithZone connection token
                        let rules = BusinessCalendar.civilTime zone

                        let calendar =
                            BusinessCalendar.calendar installation.BusinessTimeZone rules

                        do! head connection token

                        let! cipher =
                            Baseline.loadCipher
                                connection
                                installation.InstallationId
                                masterKey
                                token

                        do! Baseline.requireBootstrap installation cipher.Ledger connection token

                        return installation, cipher, calendar, rules
                    })
        }


    let openRuntime source masterKey token =
        task {
            let! installation, cipher, _, _ = openRuntimeWithCalendar source masterKey token
            return installation, cipher
        }
