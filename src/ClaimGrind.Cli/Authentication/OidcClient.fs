namespace ClaimGrind.Cli

open System
open System.Net.Http
open System.Threading
open Duende.IdentityModel.Client

/// The discovery library may derive its comparison authority from the request URI.
type internal ExactIssuer(issuer: Uri, policy: DiscoveryPolicy) =
    let endpoints = policy.AuthorityValidationStrategy
    let mutable mismatch = false

    member _.Mismatch = mismatch

    interface IAuthorityValidationStrategy with
        // Duende passes the published issuer first and the request-derived authority second.
        member _.IsIssuerNameValid(candidate, _) =
            let matches =
                String.Equals(issuer.OriginalString, candidate, StringComparison.Ordinal)

            mismatch <- mismatch || not matches

            if matches then
                AuthorityValidationResult.SuccessResult
            else
                AuthorityValidationResult.CreateError(
                    "The published issuer differs from the configured issuer."
                )

        member _.IsEndpointValid(endpoint, bases) =
            endpoints.IsEndpointValid(endpoint, bases)

module OidcClient =
    /// Uses the maintained client's default HTTPS, issuer and endpoint validation policy.
    let discover (client: HttpClient) (issuer: Uri) (cancelled: CancellationToken) =
        task {
            use deadline = HttpRequestDeadline.link client cancelled

            try
                let policy = DiscoveryPolicy(Authority = issuer.OriginalString)
                let exact = ExactIssuer(issuer, policy)
                policy.AuthorityValidationStrategy <- exact

                use request =
                    new DiscoveryDocumentRequest(Address = issuer.OriginalString, Policy = policy)

                let! response = client.GetDiscoveryDocumentAsync(request, deadline.Token)

                if exact.Mismatch then
                    return Error AccessFailure.OidcIssuerMismatch
                elif not response.IsError then
                    return Ok response
                elif response.ErrorType = ResponseErrorType.PolicyViolation then
                    return Error AccessFailure.OidcMetadataInvalid
                else
                    return Error AccessFailure.OidcMetadataUnavailable
            with
            | :? HttpRequestException
            | :? OperationCanceledException
            | :? IO.IOException -> return Error AccessFailure.OidcMetadataUnavailable
            | :? ArgumentException
            | :? InvalidOperationException -> return Error AccessFailure.OidcMetadataInvalid
        }
