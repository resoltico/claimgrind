/// Authority comes from authenticated person history. A rewrite of the grants stored in a person
/// effect's jsonb must neither grant authority, raise the Owner count, nor move a person's
/// authority version.
module ClaimGrind.IntegrationTests.StoredGrantTamperTests

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.TestSupport
open ClaimGrind.IntegrationTests.VerificationSupport

let private reader =
    PrincipalKey.human "https://issuer.example/" "grant-tamper-reader"
    |> Result.defaultWith (fun _ -> failtest "Principal")

let private read (database: PostgresFixture.Database) work =
    task {
        use! connection = database.RuntimeSource.OpenConnectionAsync token

        let tx =
            ReadTx(
                connection,
                database.Installation,
                database.Cipher,
                DateTimeOffset.UtcNow,
                token,
                ignore
            )

        return! work tx
    }

/// The owner, and a registered person granted CaseReader across the installation.
let private registered (database: PostgresFixture.Database) =
    task {
        let! admin = StoreFixtures.caseWorker database.Fixture
        let id = StoreFixtures.id database.Fixture

        let! submission =
            StoreFixtures.personSubmission
                admin.Store
                (id 100)
                reader
                (Some 0L)
                "people.register"
                (Submissions.profile DomainInputs.actorProfile)

        let! person = ApprovedService.executeSubmission admin submission token
        StoreFixtures.acceptedPeople person

        let! granted =
            StoreFixtures.grant
                admin
                (id 101)
                reader
                {
                    Role = Role.CaseReader
                    Scope = GrantTarget.Installation
                }
                true

        StoreFixtures.acceptedPeople granted

        let! person = read database (fun tx -> PersonAcquisition.principal tx reader)
        return (Option.get person).Id
    }

let private rewriteGrants database (person: ActorId) assignment parameters =
    guardedSql
        database
        $"UPDATE claimgrind.ledger_effects SET retained={assignment} WHERE part_kind='PERSON' AND part_id=$1 AND jsonb_array_length(retained->'grants')>0"
        (Array.append [| box (ActorId.value person) |] parameters)

/// Either the authenticated answer, or a refusal to read a record that fails authentication.
let private authenticated work =
    task {
        try
            let! value = work
            return Some value
        with :? RecordCorruptException ->
            return None
    }

let private addedOwner (database: PostgresFixture.Database) =
    task {
        let! person = registered database
        let! owners = read database PersonAcquisition.enabledHumanOwners
        let! version = read database (fun tx -> PersonAcquisition.authorityVersion tx person)

        do!
            rewriteGrants
                database
                person
                "jsonb_set(retained,'{grants,0,role}',to_jsonb($2::text))"
                [| box (Role.token Role.Owner) |]

        let! after = authenticated (read database PersonAcquisition.enabledHumanOwners)

        Expect.isTrue
            (after |> Option.forall ((=) owners))
            $"The Owner count stays {owners}, or the rewritten record is refused: {after}"

        let! access =
            authenticated (
                read database (fun tx ->
                    task {
                        let! state = PersonAcquisition.principal tx reader
                        return state |> Option.exists (Person.access >> Access.isEnabledHumanOwner)
                    })
            )

        Expect.isFalse (access = Some true) "The rewritten grant gives no Owner authority"

        let! moved =
            authenticated (read database (fun tx -> PersonAcquisition.authorityVersion tx person))

        Expect.isTrue
            (moved |> Option.forall ((=) version))
            $"The authority version stays {version}, or the rewritten record is refused: {moved}"
    }

let private droppedGrants (database: PostgresFixture.Database) =
    task {
        let! person = registered database
        let! version = read database (fun tx -> PersonAcquisition.authorityVersion tx person)
        Expect.isGreaterThan version 0L "The grant gave the person an authority version"
        do! rewriteGrants database person "jsonb_set(retained,'{grants}','[]'::jsonb)" [||]

        let! moved =
            authenticated (read database (fun tx -> PersonAcquisition.authorityVersion tx person))

        Expect.isTrue
            (moved |> Option.forall ((=) version))
            $"The authority version stays {version}, or the rewritten record is refused: {moved}"
    }

[<Tests>]
let tests =
    testList
        "stored grant tampering"
        [
            testCaseAsync
                "an Owner grant written into stored grants gives no authority"
                (run addedOwner)
            testCaseAsync
                "grants removed from stored grants leave the authority version"
                (run droppedGrants)
        ]
