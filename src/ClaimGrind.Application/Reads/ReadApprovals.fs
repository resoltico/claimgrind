namespace ClaimGrind.Application.Reads

open System
open System.Buffers.Text
open System.Globalization
open System.Security.Cryptography
open System.Text
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Domain

/// What a protected read may do, and what its approval leaves to report.
[<RequireQualifiedAccess>]
type internal ReadPermission =
    /// The requester needs no approval.
    | Free
    /// A new approval was accepted. The proof lets the person read on until it ends.
    | Approved of proof: string
    /// An earlier approval still counts.
    | Proven of proof: string
    /// Without a cause, nothing was wrong: the approval is missing or its time is over.
    | Refused of ApprovalProblem option

/// The approval of a read that the core declares to need one. It covers every page and every renewal
/// for one set of filters, so it leaves a proof that the client sends along until its fixed end.
module internal ReadApprovals =
    /// Counted from the approving sign-in, however often the person reads on.
    let lifetime = TimeSpan.FromMinutes 30.

    /// Only a person can sign in again. A service account's credential is a secret of its own, and
    /// no second factor could protect it.
    let private required principal query =
        let kind, _, _ = PrincipalKey.parts principal
        QueryTaskId.requiresApproval query && kind = PrincipalKind.Human

    let private ends (approval: VerifiedApproval) =
        approval.SignIn.AuthenticatedAt.ToUnixTimeSeconds()
        + int64 lifetime.TotalSeconds
        |> DateTimeOffset.FromUnixTimeSeconds

    let private commitment (tx: ReadTx) principal request ends =
        ApprovalFingerprint.trailProof tx.InstallationId principal request ends
        |> tx.Cipher.ApprovedReadCommitment
        |> Base64Url.EncodeToString

    let private seal tx principal request (ends: DateTimeOffset) =
        ends.ToUnixTimeSeconds().ToString CultureInfo.InvariantCulture
        + "."
        + commitment tx principal request ends

    /// Reads the end from the proof itself, because the check covers it.
    let private stated (proof: string) =
        match proof.IndexOf '.' with
        | -1 -> None
        | delimiter ->
            match
                Int64.TryParse(
                    proof.AsSpan(0, delimiter),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture
                )
            with
            | true, seconds when seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() ->
                Some(DateTimeOffset.FromUnixTimeSeconds seconds)
            | _ -> None

    let private proven tx principal request (proof: string) =
        match stated proof with
        | Some ends when
            CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes proof,
                Encoding.UTF8.GetBytes(seal tx principal request ends)
            )
            // No sign-in can give more time than this, so a longer one was not made here.
            && ends - tx.ObservedAt <= lifetime + CredentialFreshness.maximumLead
            ->
            if tx.ObservedAt < ends then
                ReadPermission.Proven proof
            else
                ReadPermission.Refused None
        | _ -> ReadPermission.Refused(Some ApprovalProblem.Unverified)

    let private approved (services: ServiceContext) (tx: ReadTx) request =
        match services.Approval, services.ReadApproval.Id with
        | PresentedApproval.Missing, _ -> ReadPermission.Refused None
        | PresentedApproval.Unusable problem, _ -> ReadPermission.Refused(Some problem)
        // The fingerprint covers the ID, so an approval that came without it fits no request.
        | PresentedApproval.Verified _, None ->
            ReadPermission.Refused(Some ApprovalProblem.OtherRequest)
        | PresentedApproval.Verified approval, Some id ->
            let fingerprint =
                ApprovalFingerprint.ofTrail tx.InstallationId services.Principal id request

            match Approvals.problem services.Principal tx.ObservedAt fingerprint approval with
            | None -> ends approval |> seal tx services.Principal request |> ReadPermission.Approved
            | problem -> ReadPermission.Refused problem

    /// Decides from the verified requester, never from what the client says about itself. The filters
    /// are those the client wrote, which the person approved, not what they were resolved to.
    let trail (services: ServiceContext) (tx: ReadTx) (request: DisclosureTrailRequest) =
        if not (required services.Principal QueryTaskId.DisclosureTrail) then
            ReadPermission.Free
        else
            match services.ReadApproval.Proof with
            | None -> approved services tx request
            | Some proof ->
                match proven tx services.Principal request proof with
                | ReadPermission.Refused problem ->
                    // An approval beside a proof that no longer counts is a new one.
                    match approved services tx request with
                    | ReadPermission.Refused None -> ReadPermission.Refused problem
                    | permission -> permission
                | permission -> permission

    /// A read may run again, so what its last run found is reported after it ends. Reading on with a
    /// proof reports nothing: the page renews itself every few seconds.
    let report (services: ServiceContext) query actor permission =
        let event security problem =
            SecurityEvents.reportWith
                security
                [
                    SecurityEventDetail.Approval(
                        ApprovedRequest.Read(services.ReadApproval.Id, query),
                        ActorId.value actor,
                        problem
                    )
                ]

        match permission with
        | ReadPermission.Free
        | ReadPermission.Refused None -> ()
        | ReadPermission.Refused problem -> event SecurityEvent.ApprovalRefused problem
        | ReadPermission.Approved proof ->
            event SecurityEvent.ApprovalUsed None
            services.ReadApproval.Proved proof
        | ReadPermission.Proven proof -> services.ReadApproval.Proved proof
