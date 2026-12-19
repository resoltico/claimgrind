namespace ClaimGrind.Application.Storage

open ClaimGrind.Application.Verification

open ClaimGrind.Application.Reads

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open System
open System.Threading
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.RecordFormat

module internal InstallationStatus =
    let readConnection connection (installation: Installation) token =
        task {
            let! _ = Transactions.configure connection Transactions.timeouts token
            let! instant = SessionRows.now connection token
            let! mode = RegisterMaintenanceStore.read connection token
            let! generation = RegisterMaintenanceStore.publicationGeneration connection token

            let! owner =
                DatabaseSession.rows
                    connection
                    "SELECT a.actor_id,a.principal_kind,a.issuer,a.subject,a.enabled,a.display_name,a.contact FROM claimgrind.actors a JOIN claimgrind.ledger_effects e ON e.part_id=a.actor_id WHERE e.aggregate_kind='PERSON' AND e.revision=1 ORDER BY e.operation_sequence,e.effect_index LIMIT 1"
                    [||]
                    token

            let owner =
                owner
                |> List.tryExactlyOne
                |> Option.map (Projections.actorRow >> Actor.currentReference)


            let! rows =
                DatabaseSession.rows
                    connection
                    ("SELECT sequence,entry_hash,(SELECT count(*) FROM claimgrind.actors),(SELECT count(*) FROM claimgrind.cases),(SELECT count(*) FROM claimgrind.sessions),(SELECT count(*) FROM claimgrind.sessions WHERE "
                     + SessionRows.expiredPredicate
                     + "),(SELECT count(*) FROM claimgrind.case_work),(SELECT count(*) FROM claimgrind.reminders) FROM claimgrind.ledger_head")
                    [| box instant |]
                    token

            match rows with
            | [ row ] ->
                return
                    {
                        InstallationId = installation.InstallationId
                        Baseline = Baseline.identifier
                        BaselineSha256 = Convert.ToHexStringLower Baseline.digest
                        BusinessTimeZone = installation.BusinessTimeZone
                        ObservedAt = instant
                        Position =
                            StoredEntries.position
                                (DatabaseSession.value 0 row)
                                (DatabaseSession.value 1 row)
                        Maintenance = mode
                        RecoveryPublicationGeneration = generation
                        InstallationFormat = InstallationFormat.Current
                        InitialOwner = owner
                        Actors = DatabaseSession.value 2 row
                        Cases = DatabaseSession.value 3 row
                        Sessions = DatabaseSession.value 4 row
                        ExpiredSessions = DatabaseSession.value 5 row
                        WorkRecords = DatabaseSession.value 6 row
                        Reminders = DatabaseSession.value 7 row
                    }
            | _ -> return raise (RecordCorruptException "Ledger head is absent.")
        }

    let read (source: NpgsqlDataSource) masterKey token =
        DatabaseSession.read source token (fun connection ->
            task {
                do! AdministrationAdmission.require connection token
                let! installation = Baseline.require connection token

                use! cipher =
                    Baseline.loadCipher connection installation.InstallationId masterKey token

                do! Baseline.requireBootstrap installation cipher.Ledger connection token

                return! readConnection connection installation token
            })
