module ClaimGrind.TestSupport.StoreContractReads

open ClaimGrind.TestSupport

open ClaimGrind.Wire
open ClaimGrind.Presentation
open System
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport.StoreFixtures

let internal withFixture factory run =
    async {
        let! fixture = factory () |> Async.AwaitTask

        try
            do! run fixture |> Async.AwaitTask
        finally
            fixture.Dispose()
    }

let internal storedPage result =
    result |> Result.defaultWith (fun _ -> failtest "Store read failed")

[<NoComparison>]
type internal HistoryInspection =
    {
        Case: StoredCase option
        Entries: StoredEffect list
        Next: EffectPosition option
    }

let internal caseTimeline fixture reference before limit =
    fixture.Store.Read(
        {
            ReadOperation.Work =
                (fun tx ->
                    task {
                        let! current =
                            match caseTarget fixture reference with
                            | CaseSelector.Id id -> FamilyReads.findCase tx id
                            | CaseSelector.Reference reference ->
                                FamilyReads.findCaseByReference tx reference

                        let id =
                            current
                            |> Option.map _.CaseId
                            |> Option.defaultWith (fun () ->
                                failtest "Expected a case history target")

                        let! page =
                            LedgerReads.timelinePage
                                tx
                                ({
                                    TimelineStorage.PageQuery.CaseId = id
                                    Filter = Some TimelineFilter.Facts
                                    Range = None
                                    BeforePosition = before
                                    Limit = limit
                                })

                        return
                            {
                                Case = current
                                Entries = page.Items
                                Next = page.Next
                            }
                    })
            Requester = ignore
            CancellationToken = CancellationToken.None
        }
    )

let internal casePage fixture principal visibility after limit =
    fixture.Store.Read(
        {
            ReadOperation.Work =
                (fun tx ->
                    task {
                        let! actor = AccessReads.accessCases tx (principal, [])

                        return!
                            FamilyReads.casePage
                                tx
                                ({
                                    TransactionPages.CaseQuery.Selection =
                                        {
                                            DateBasis = DomainInputs.workBasis
                                            Visibility = visibility
                                            ActorId = actor.Actor.Value.ActorId
                                            ReadRoles = Access.readRoles principal
                                            ForbiddenRoles = Access.invalidRoles principal
                                            Filter =
                                                { CaseListFilter.empty<CaseSearchText> with
                                                    Order = Some CaseListOrder.Reference
                                                }
                                        }
                                    AfterPosition = after
                                    Limit = limit
                                })
                    })
            Requester = ignore
            CancellationToken = CancellationToken.None
        }
    )

let internal listCases fixture visibility after limit =
    casePage fixture fixture.Owner visibility after limit

let internal existingCaseId fixture reference =
    task {
        let! result =
            fixture.Store.Read
                {
                    Work =
                        fun tx ->
                            match caseTarget fixture reference with
                            | CaseSelector.Id id -> FamilyReads.findCase tx id
                            | CaseSelector.Reference reference ->
                                FamilyReads.findCaseByReference tx reference
                    Requester = ignore
                    CancellationToken = CancellationToken.None
                }

        return
            match result with
            | Ok(Some record) -> record.CaseId
            | _ -> failtest "Expected existing case identity"

    }

let internal assignedReader fixture (actor: ServiceContext) =
    task {
        let principal =
            PrincipalKey.human "https://issuer.example/" "assigned-reader"
            |> Result.defaultWith (string >> failtest)

        let! registered =
            ((task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 15))
                        (principal)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (
                            ClaimGrind.TestSupport.DomainInputs.actorProfile
                        ))

                return!
                    ApprovedService.executeSubmission (actor) submission ((CancellationToken.None))
            }))

        acceptedPeople registered

        let! granted =
            grant
                actor
                (id fixture 16)
                principal
                {
                    Role = Role.CaseReader
                    Scope = ((caseGrant fixture "C"))
                }
                true

        acceptedPeople granted

        return principal
    }

let internal registerReader fixture (owner: ServiceContext) target =
    task {
        let! registered =
            ((task {
                let! submission =
                    ClaimGrind.TestSupport.StoreFixtures.personSubmission
                        (fixture.Store)
                        ((id fixture 2))
                        (target)
                        (None)
                        "people.register"
                        (ClaimGrind.TestSupport.Submissions.profile (
                            ClaimGrind.TestSupport.DomainInputs.actorProfile
                        ))

                return!
                    ApprovedService.executeSubmission (owner) submission ((CancellationToken.None))
            }))

        acceptedPeople registered

        let! added =
            grant
                owner
                (id fixture 3)
                target
                {
                    Role = Role.CaseReader
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople added
    }
