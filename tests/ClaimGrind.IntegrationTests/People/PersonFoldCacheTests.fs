/// The writer keeps folded people in memory between transactions. Only committed history may enter
/// that memory: a change that was rolled back leaves nothing a later one could be mistaken for.
module ClaimGrind.IntegrationTests.PersonFoldCacheTests

open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

/// Performs each write completely, reads its receipt, then rolls it back.
let private rollingBack (store: IStore) =
    { new IStore with
        member _.KeyAttachment attachment = store.KeyAttachment attachment
        member _.Context query = store.Context query
        member _.Read operation = store.Read operation
        member _.RecordDisclosure(event, token) = store.RecordDisclosure(event, token)

        member _.Write operation =
            store.Write
                { operation with
                    Work =
                        fun tx ->
                            task {
                                match! operation.Work tx with
                                | Verdict.Proceed _ ->
                                    return Verdict.Fail CoreFault.StoreUnavailable
                                | other -> return other
                            }
                }
    }

let private find (services: ServiceContext) =
    task {
        let! person =
            services.Store.Read
                {
                    Work = (fun tx -> PersonAcquisition.principal tx services.Principal)
                    Requester = ignore
                    CancellationToken = token
                }

        return
            person
            |> Result.defaultWith (fun failure -> failtestf "The person is read, got %A" failure)
            |> Option.get
    }

let private name (person: Person) =
    person.Actor.Profile |> Option.map (_.DisplayName >> PartyName.format)

let private key (database: PostgresFixture.Database) person =
    struct (database.Installation.InstallationId, ActorId.value person)

/// A new person takes the identity of the operation that registers it, so the rolled-back
/// registration and its retry share person, revision, sequence and operation.
let private retryAfterRollback (database: PostgresFixture.Database) =
    task {
        let owner = operatorCore database.Fixture database.Fixture.Owner

        let provision services name =
            Service.provisionOwner
                services
                (id database.Fixture 1)
                { DomainInputs.ownerProfile with
                    DisplayName = name
                }
                []
                token

        let! undone =
            provision
                { owner with
                    Store = rollingBack owner.Store
                }
                "Synthetic first"

        Expect.equal
            undone
            (Ok(Verdict.Fail CoreFault.StoreUnavailable))
            "The first attempt is rolled back"

        let person = ActorId.create (id database.Fixture 1) |> Option.get

        Expect.isNone
            (PersonAcquisition.folds.Find(key database person))
            "Nothing of the rolled-back change is kept"

        match! provision owner "Synthetic second" with
        | Ok(Verdict.Proceed _) -> ()
        | other -> failtestf "The retry is accepted, got %A" other

        let! person = find owner
        Expect.equal (name person) (Some "Synthetic second") "Only the committed person is present"
        let! _ = verified database
        ()
    }

let private subject =
    PrincipalKey.human "https://issuer.example/" "fold-cache-target"
    |> Result.defaultWith (string >> invalidOp)

/// A person with a profile whose fold is in memory.
let private kept (database: PostgresFixture.Database) =
    task {
        let! owner = caseWorker database.Fixture

        let! submission =
            personSubmission
                owner.Store
                (id database.Fixture 50)
                subject
                (Some 0L)
                "people.register"
                (Submissions.profile DomainInputs.actorProfile)

        let! outcome = ApprovedService.executeSubmission owner submission token
        acceptedPeople outcome
        let! person = find { owner with Principal = subject }

        let fold =
            PersonAcquisition.folds.Find(key database person.Id)
            |> Option.defaultWith (fun () -> failtest "Reading the person keeps its fold")

        return owner, person, fold
    }

/// A fold that disagrees with the ledger is a stale memory, not a finding about the register.
let private mismatchRefolds database =
    task {
        let! owner, person, fold = kept database
        let key = key database person.Id
        let other = Array.map (fun value -> value ^^^ 1uy) fold.EntryHash
        let! administrator = find owner

        PersonAcquisition.folds.Keep(
            key,
            { fold with
                EntryHash = other
                Person = administrator
            }
        )

        let! read = find { owner with Principal = subject }
        Expect.equal read person "The person is refolded from the ledger"

        Expect.equal
            (PersonAcquisition.folds.Find key |> Option.map _.EntryHash)
            (Some fold.EntryHash)
            "The refolded person replaces the stale one"
    }

let private erasedProfileLeaves database =
    task {
        let! owner, person, before = kept database
        let key = key database person.Id
        Expect.isSome (name before.Person) "The kept fold holds the profile"

        let! outcome =
            ApprovedService.executeSubmission
                owner
                (Submissions.create
                    "people.eraseProfile"
                    (id database.Fixture 51)
                    (Binding.People(person.Id, person.Revision))
                    Map.empty)
                token

        acceptedPeople outcome

        let profile () =
            PersonAcquisition.folds.Find key |> Option.bind (_.Person >> name)

        Expect.isNone (profile ()) "The erased profile left the memory"
        // What a read whose snapshot predates the erasure does when it finishes after it.
        PersonAcquisition.folds.Keep(key, before)
        Expect.isNone (profile ()) "An older read cannot bring the erased profile back"
        let! after = find { owner with Principal = subject }
        Expect.isNone (name after) "The person has no profile"
        Expect.isSome (PersonAcquisition.folds.Find key) "The person is kept again without it"
    }

let private sizeIsBounded database =
    task {
        let! _, _, fold = kept database
        let weight = PersonFolds.Weight fold
        let folds = PersonFolds(10L * weight)

        let key number =
            struct (System.Guid.Empty, id database.Fixture number)

        for number in 0..99 do
            folds.Keep(key number, fold)
            folds.Keep(key number, fold)
            Expect.isLessThanOrEqual folds.Size (10L * weight) "The size stays within its capacity"
            Expect.isSome (folds.Find(key number)) "The latest person is kept"

        folds.Forget(key 99)
        Expect.equal folds.Size (9L * weight) "A person counts once, until forgotten"
        let small = PersonFolds(weight - 1L)
        small.Keep(key 0, fold)
        Expect.isNone (small.Find(key 0)) "A person larger than the capacity is not kept"
    }

[<Tests>]
let tests =
    testList
        "person fold cache"
        [
            testCaseAsync
                "a change retried under its operation after a rollback is folded from its own record"
                (run retryAfterRollback)
            testCaseAsync "a fold of another entry is dropped and refolded" (run mismatchRefolds)
            testCaseAsync "an erased profile leaves the memory for good" (run erasedProfileLeaves)
            testCaseAsync "the memory is bounded by size" (run sizeIsBounded)
        ]
