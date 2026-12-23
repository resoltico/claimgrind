/// What the seeder does with each operation's reply, as the CLI and Web client settle a write.
module ClaimGrind.LedgerSeeder.Settlement

open System
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire

[<RequireQualifiedAccess>]
type Next =
    | Recorded
    /// The change is recorded but not yet anchored: send it once more after this delay.
    | ResendAfter of TimeSpan
    | Unsettled

/// `resent` says whether this reply answers the one permitted resend.
let next resent (outcome: ExecuteResult) =
    match outcome with
    | ExecuteResult.Accepted _ -> Next.Recorded
    // The resend confirms the change the first send recorded.
    | ExecuteResult.AlreadyAccepted _ when resent -> Next.Recorded
    | ExecuteResult.CommittedUnanchored when not resent ->
        Next.ResendAfter(
            TimeSpan.FromSeconds(float ApplicationReplyHttp.unwitnessedRetryAfterSeconds)
        )
    | _ -> Next.Unsettled
