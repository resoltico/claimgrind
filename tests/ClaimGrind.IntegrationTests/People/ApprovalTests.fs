module ClaimGrind.IntegrationTests.ApprovalTests

open System
open System.Collections.Concurrent
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures

let private token = System.Threading.CancellationToken.None

let private human subject =
    PrincipalKey.human "https://issuer.example/" subject
    |> Result.defaultWith (string >> failtest)

let private named name =
    Submissions.profile
        { DomainInputs.actorProfile with
            DisplayName = name
        }

let private verified approval =
    match approval with
    | PresentedApproval.Verified value -> value
    | other -> failtestf "The fixture approves a valid submission: %A" other

let private eachCondition () =
    task {
        let! database = PostgresFixture.create ()
        let fixture = database.Fixture

        use _owned =
            { new IDisposable with
                member _.Dispose() = fixture.Dispose()
            }

        let! owner = bootstrap fixture

        let observed =
            ConcurrentQueue<SecurityEvent * Guid * TaskId * ApprovalProblem option>()

        let operations = set [ for number in 10..14 -> id fixture number ]

        // Other tests in this process report to the same place; only these operations count here.
        use _subscription =
            Runtime.subscribeSecurityEvents (fun value ->
                for detail in value.Details do
                    match detail with
                    | SecurityEventDetail.Approval(ApprovedRequest.Change(operation, command),
                                                   actor,
                                                   problem) when Set.contains operation operations ->
                        observed.Enqueue(value.Event, actor, command, problem)
                    | _ -> ())

        let events () =
            let values = observed.ToArray() |> Array.toList
            observed.Clear()
            values

        let register number subject profile =
            personSubmission
                fixture.Store
                (id fixture number)
                (human subject)
                (Some 0L)
                "people.register"
                profile

        let send approval submission =
            task {
                let! reply =
                    Service.executeSubmission (Service.withApproval approval owner) submission token

                return reply.Outcome
            }

        let! submission = register 10 "approved" (named "As approved")
        let now = DateTimeOffset.UtcNow
        let valid = ApprovedService.approvalAt now owner submission |> verified

        // What a different request would have been approved with.
        let approvalOf other =
            ApprovedService.approvalAt now owner other |> verified

        let! otherName = register 10 "approved" (named "Altered after the approval")
        let! otherAccount = register 10 "another" (named "As approved")
        let! otherOperation = register 11 "approved" (named "As approved")

        let! otherCommand =
            personSubmission
                fixture.Store
                (id fixture 10)
                (human "approved")
                (Some 0L)
                "people.admit"
                (named "As approved"
                 |> Map.add
                     (Submissions.input InputTarget.Grants)
                     (SubmissionValue.Rows
                         [
                             Submissions.grant
                                 {
                                     Role = Role.CaseReader
                                     Scope = GrantTarget.Installation
                                 }
                         ]))

        let signedIn issued authenticated =
            { valid with
                SignIn =
                    {
                        IssuedAt = issued
                        AuthenticatedAt = authenticated
                    }
            }

        let refuse name approval expected =
            task {
                let! outcome = send approval submission
                Expect.equal outcome (ExecuteResult.Rejected Refusal.ApprovalRequired) name

                Expect.equal
                    (events ()
                     |> List.map (fun (event, _, command, problem) -> event, command, problem))
                    (expected
                     |> Option.map (fun problem ->
                         SecurityEvent.ApprovalRefused,
                         TaskId.ofLiteral "people.register",
                         Some problem)
                     |> Option.toList)
                    $"What the log says of {name}"
            }

        do! refuse "no approval" PresentedApproval.Missing None

        do!
            refuse
                "an unverified token"
                (PresentedApproval.Unusable ApprovalProblem.Unverified)
                (Some ApprovalProblem.Unverified)

        do!
            refuse
                "a sign-in without an accepted method"
                (PresentedApproval.Unusable ApprovalProblem.SecondFactorMissing)
                (Some ApprovalProblem.SecondFactorMissing)

        for name, approval, problem in
            [
                "another person's approval",
                { valid with
                    Person = human "somebody-else"
                },
                ApprovalProblem.OtherPerson
                "a request whose input was altered",
                approvalOf otherName,
                ApprovalProblem.OtherRequest
                "a request for another account",
                approvalOf otherAccount,
                ApprovalProblem.OtherRequest
                "another operation", approvalOf otherOperation, ApprovalProblem.OtherRequest
                "another command", approvalOf otherCommand, ApprovalProblem.OtherRequest
                "a fingerprint that is none",
                { valid with Fingerprint = "" },
                ApprovalProblem.OtherRequest
                "a sign-in more than five minutes ago",
                signedIn (now.AddMinutes -5.1) (now.AddMinutes -5.1),
                ApprovalProblem.Expired
                "a new token for a sign-in more than five minutes ago",
                signedIn now (now.AddMinutes -5.1),
                ApprovalProblem.Expired
                "a sign-in ahead of the clock",
                signedIn (now.AddMinutes 1.) (now.AddMinutes 1.),
                ApprovalProblem.Expired
                "a sign-in later than its token",
                signedIn (now.AddSeconds -10.) now,
                ApprovalProblem.Expired
            ] do
            do! refuse name (PresentedApproval.Verified approval) (Some problem)

        // The same operation is accepted for the first time, so no refusal above recorded it.
        let fourMinutes = now.AddMinutes -4.

        let! accepted =
            send (PresentedApproval.Verified(signedIn fourMinutes fourMinutes)) submission

        match accepted with
        | ExecuteResult.Accepted _ -> ()
        | other -> failtestf "A valid approval lets its request through: %A" other

        match events () with
        | [ SecurityEvent.ApprovalUsed, actor, command, None ] ->
            Expect.equal command submission.Task "The used approval names its command"
            Expect.notEqual actor Guid.Empty "and who confirmed"
        | other -> failtestf "One used approval is reported: %A" other

        for name, approval in
            [
                "without an approval", PresentedApproval.Missing
                "with one that is no longer valid",
                PresentedApproval.Unusable ApprovalProblem.Expired
            ] do
            let! repeated = send approval submission

            match repeated with
            | ExecuteResult.AlreadyAccepted _ -> ()
            | other -> failtestf "A recorded request answers its receipt %s: %A" name other

        let! used = send (PresentedApproval.Verified valid) otherOperation

        Expect.equal
            used
            (ExecuteResult.Rejected(Refusal.People PeopleRefusal.ActorAlreadyRegistered))
            "Another reason to refuse comes before the approval"

        Expect.isEmpty (events ()) "Neither a receipt nor another refusal uses an approval"

        // A person without the right is not asked to sign in for nothing.
        let! forbidden = register 12 "third" (named "Third")

        let! reply =
            Service.executeSubmission (core fixture (human "approved")) forbidden token

        match reply.Outcome with
        | ExecuteResult.Rejected(Refusal.Access _) -> ()
        | other -> failtestf "The ordinary refusal comes first: %A" other

        // Reviewing is free, and an ordinary command never looks at an approval.
        let! review = Service.previewSubmission owner forbidden token

        match review.Outcome with
        | Outcome.Succeeded(Previewed.Reviewed _) -> ()
        | other -> failtestf "A review needs no approval: %A" other

        Expect.isEmpty (events ()) "No approval was used or refused"
    }

[<Tests>]
let tests =
    testCaseTask
        "an approval counts only for its own request, person and five minutes, and only where one is needed"
        eachCondition
