/// Commands sent the way a person sends them after confirming each one that needs it. The tests of
/// the approval itself call the service directly.
module ClaimGrind.TestSupport.ApprovedService

open System
open ClaimGrind.Application
open ClaimGrind.Application.Contracts

let private signedIn authenticated (service: ServiceContext) fingerprint =
    PresentedApproval.Verified
        {
            Person = service.Principal
            Fingerprint = ApprovalFingerprint.text fingerprint
            SignIn =
                {
                    IssuedAt = authenticated
                    AuthenticatedAt = authenticated
                }
        }

let approvalAt authenticated (service: ServiceContext) submission =
    ApprovalFingerprint.ofSubmission service.InstallationId service.Principal submission
    |> Option.map (signedIn authenticated service)
    |> Option.defaultValue PresentedApproval.Missing

/// The approval of the disclosure trail with these filters, under the ID its client chose.
let trailApprovalAt authenticated (service: ServiceContext) approval request =
    ApprovalFingerprint.ofTrail service.InstallationId service.Principal approval request
    |> signedIn authenticated service

let approve service submission =
    Service.withApproval (approvalAt DateTimeOffset.UtcNow service submission) service

let executeSubmission service submission token =
    Service.executeSubmission (approve service submission) submission token

let executeDisclosing service submission token =
    Service.Disclosure.executeSubmission (approve service submission) submission token

let disclosureTrail service request token =
    let approval = Guid.NewGuid()

    let approved =
        service
        |> Service.withApproval (trailApprovalAt DateTimeOffset.UtcNow service approval request)
        |> Service.withReadApproval
            { PresentedReadApproval.missing with
                Id = Some approval
            }

    Service.disclosureTrail approved request token
