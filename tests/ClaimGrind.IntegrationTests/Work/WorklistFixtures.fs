module internal ClaimGrind.IntegrationTests.WorklistFixtures

open System
open System.Threading
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures

let token = CancellationToken.None

type ExpectedCase =
    {
        Reference: string
        Lifecycle: Lifecycle
        Status: CaseStatus option
        Progress: CaseProgress option
        Claimant: string
        Insurer: string
        Revision: int64
    }

let private live reference lifecycle (status, progress) (claimant, insurer) revision =
    {
        Reference = reference
        Lifecycle = lifecycle
        Status = Some status
        Progress = Some progress
        Claimant = claimant
        Insurer = insurer
        Revision = revision
    }

// Hand-authored states and revisions are independent of projection/filter helpers.
let cases =
    [
        live
            "mix-04"
            Lifecycle.Active
            (CaseStatus.Opened, CaseProgress.Undecided)
            ("Rīgas %", "Ātra ¨")
            3L
        live
            "WORK-09"
            Lifecycle.Voided
            (CaseStatus.Closed, CaseProgress.Paid)
            ("Rīgas_", "Other")
            5L
        live
            "work-02"
            Lifecycle.Active
            (CaseStatus.Closed, CaseProgress.Decided)
            ("Back\\slash", "Other")
            3L
        live
            "Work-12"
            Lifecycle.Voided
            (CaseStatus.Opened, CaseProgress.Undecided)
            ("ＦＵＬＬ claimant", "Other")
            2L
        live
            "work-01"
            Lifecycle.Active
            (CaseStatus.Opened, CaseProgress.Paid)
            ("Ordinary", "Ātra ¨")
            3L
        live
            "Work-10"
            Lifecycle.Voided
            (CaseStatus.Closed, CaseProgress.Undecided)
            ("Ordinary", "Other")
            3L
        live
            "work-06"
            Lifecycle.Active
            (CaseStatus.Closed, CaseProgress.Paid)
            ("Ordinary", "Other")
            4L
        live
            "work-03"
            Lifecycle.Voided
            (CaseStatus.Opened, CaseProgress.Decided)
            ("Ordinary", "Other")
            3L
        live
            "Work-11"
            Lifecycle.Active
            (CaseStatus.Opened, CaseProgress.Decided)
            ("Ordinary", "Other")
            2L
        live
            "work-08"
            Lifecycle.Voided
            (CaseStatus.Closed, CaseProgress.Decided)
            ("Ordinary", "Other")
            4L
        live
            "work-05"
            Lifecycle.Active
            (CaseStatus.Closed, CaseProgress.Undecided)
            ("Ordinary", "Other")
            2L
        live
            "work-07"
            Lifecycle.Voided
            (CaseStatus.Opened, CaseProgress.Paid)
            ("Ordinary", "Other")
            4L
        {
            Reference = "work-13"
            Lifecycle = Lifecycle.Erased
            Status = None
            Progress = None
            Claimant = "Private erased"
            Insurer = "Private insurer"
            Revision = 4L
        }
    ]

let lifecycleSets =
    [
        []
        [ Lifecycle.Active ]
        [ Lifecycle.Voided ]
        [ Lifecycle.Erased ]
        [ Lifecycle.Active; Lifecycle.Voided ]
        [ Lifecycle.Active; Lifecycle.Erased ]
        [ Lifecycle.Voided; Lifecycle.Erased ]
        [ Lifecycle.Active; Lifecycle.Voided; Lifecycle.Erased ]
    ]

let statusSets =
    [
        []
        [ CaseStatus.Opened ]
        [ CaseStatus.Closed ]
        [ CaseStatus.Opened; CaseStatus.Closed ]
    ]

let private originalProgressSets =
    [
        []
        [ CaseProgress.Undecided ]
        [ CaseProgress.Decided ]
        [ CaseProgress.PartlyPaid ]
        [ CaseProgress.Paid ]
        [ CaseProgress.Undecided; CaseProgress.Decided ]
        [ CaseProgress.Undecided; CaseProgress.PartlyPaid ]
        [ CaseProgress.Undecided; CaseProgress.Paid ]
        [ CaseProgress.Decided; CaseProgress.PartlyPaid ]
        [ CaseProgress.Decided; CaseProgress.Paid ]
        [ CaseProgress.PartlyPaid; CaseProgress.Paid ]
        [ CaseProgress.Undecided; CaseProgress.Decided; CaseProgress.PartlyPaid ]
        [ CaseProgress.Undecided; CaseProgress.Decided; CaseProgress.Paid ]
        [ CaseProgress.Undecided; CaseProgress.PartlyPaid; CaseProgress.Paid ]
        [ CaseProgress.Decided; CaseProgress.PartlyPaid; CaseProgress.Paid ]
        [
            CaseProgress.Undecided
            CaseProgress.Decided
            CaseProgress.PartlyPaid
            CaseProgress.Paid
        ]
    ]

let progressSets =
    originalProgressSets
    @ (originalProgressSets
       |> List.map (fun values -> values @ [ CaseProgress.Overpaid ]))

let orders = Vocabulary.all CaseListOrder.vocabulary

let limits = [ 1; 2; 3; 5; 50 ]

[<NoEquality; NoComparison>]
type WorklistFixture =
    {
        Service: ServiceContext
        Database: PostgresFixture.Database
        IssuedReferences: Map<string, string>
    }

let private execute fixture request =
    task {
        let! reply = ApprovedService.executeSubmission fixture.Service ((request)) token
        accepted reply |> ignore
    }

let private seedCase fixture (sequence: int ref) (expected: ExpectedCase) =
    task {
        let mutable revision = 0L

        let apply taskName values =
            task {
                sequence.Value <- sequence.Value + 1

                do!
                    execute
                        fixture
                        (request
                            fixture.Database.Fixture
                            sequence.Value
                            expected.Reference
                            revision
                            taskName
                            values)

                revision <- revision + 1L
            }

        let registration =
            DomainInputs.registrationWith
                [
                    BusinessField.PolicyNumber, expected.Claimant
                    BusinessField.InsurerClaimReference, expected.Insurer
                ]
                DomainInputs.registration

        do!
            apply
                "case.open"
                (ClaimGrind.TestSupport.Submissions.fields (RegistrationInput.values (registration)))

        if expected.Progress <> Some CaseProgress.Undecided then
            do!
                apply
                    "case.decide"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        DecisionInput.values (DomainInputs.decision)
                    ))

        if
            expected.Progress = Some CaseProgress.Paid
            || expected.Lifecycle = Lifecycle.Erased
        then
            do!
                apply
                    "case.recordPayment"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        PaymentInput.values (DomainInputs.payment)
                    ))

        if expected.Status = Some CaseStatus.Closed then
            do! apply "case.close" (CaseTransitionInputs.closed)

        if expected.Lifecycle = Lifecycle.Voided then
            do!
                apply
                    "case.void"
                    (Map.ofList
                        [
                            TaskInputId.Target InputTarget.Reason,
                            ClaimGrind.Application.Contracts.SubmissionValue.Text(
                                "Synthetic worklist correction"
                            )
                        ])

        if expected.Lifecycle = Lifecycle.Erased then
            do! apply "case.erase" (Map.empty)
    }

let prepare () =
    task {
        let! database = PostgresFixture.create ()

        try
            let! service = caseWorker database.Fixture

            let! stewardship =
                grant
                    service
                    (id database.Fixture 902000)
                    database.Fixture.Owner
                    {
                        Role = Role.DataSteward
                        Scope = GrantTarget.Installation
                    }
                    true

            acceptedPeople stewardship

            let fixture =
                {
                    Service = service
                    Database = database
                    IssuedReferences = Map.empty
                }

            let sequence = ref 1000

            for expected in cases do
                do! seedCase fixture sequence expected
            // An older case changes last: RECENT cannot mean creation or reference order.
            do!
                execute
                    fixture
                    (request
                        (database.Fixture)
                        (2001)
                        ("mix-04")
                        (1L)
                        "case.close"
                        (CaseTransitionInputs.closed))

            do!
                execute
                    fixture
                    (request
                        (database.Fixture)
                        (2002)
                        ("mix-04")
                        (2L)
                        "case.reopen"
                        (CaseTransitionInputs.reopened))

            let references =
                cases
                |> List.map (fun item ->
                    item.Reference, issuedCaseReference database.Fixture item.Reference)
                |> Map.ofList

            return
                { fixture with
                    IssuedReferences = references
                }
        with error ->
            FixtureDisposal.afterFailure error [ database.Fixture.Dispose ]
            return raise error
    }

let run action =
    async {
        let! fixture = prepare () |> Async.AwaitTask

        try
            do! action fixture |> Async.AwaitTask
        finally
            fixture.Database.Fixture.Dispose()
    }

let private selected values candidate =
    List.isEmpty values
    || candidate |> Option.exists (fun value -> List.contains value values)

let expected fixture (filter: CaseListFilter<string>) =
    let issued (row: ExpectedCase) = fixture.IssuedReferences[row.Reference]
    let recent = List.head cases :: (List.tail cases |> List.rev)

    let ordered =
        match (CaseListFilter.effectiveOrder filter) with
        | CaseListOrder.NextReminder // These foundation witnesses have no scheduled follow-up.
        | CaseListOrder.Reference ->
            cases
            |> List.sortWith (fun a b ->
                StringComparer.OrdinalIgnoreCase.Compare(issued a, issued b))
        | CaseListOrder.Recent -> recent
        | CaseListOrder.Received ->
            cases
            |> List.sortWith (fun a b ->
                let erased =
                    compare (a.Lifecycle = Lifecycle.Erased) (b.Lifecycle = Lifecycle.Erased)

                if erased <> 0 then
                    erased
                else
                    StringComparer.OrdinalIgnoreCase.Compare(issued a, issued b))

    ordered
    |> List.filter (fun row ->
        selected filter.Lifecycles (Some row.Lifecycle)
        && selected filter.Statuses row.Status
        && selected filter.Progress row.Progress)
