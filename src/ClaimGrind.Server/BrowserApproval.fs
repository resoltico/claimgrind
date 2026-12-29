namespace ClaimGrind.Server

open System
open System.Globalization
open System.Security.Claims
open Microsoft.AspNetCore.Authentication
open Microsoft.AspNetCore.DataProtection
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain

/// An approval that a browser asked for. It returns to that browser alone, sealed in a cookie named
/// for the operation, so a copy of the person's session cookie does not bring it along.
module internal BrowserApproval =
    [<Literal>]
    let private Purpose = "ClaimGrind.BrowserApproval"

    let private operationProperty = "ClaimGrind.ApprovalOperation"
    let private fingerprintProperty = "ClaimGrind.ApprovalFingerprint"
    let private issuerProperty = "ClaimGrind.ApprovalIssuer"
    let private subjectProperty = "ClaimGrind.ApprovalSubject"
    let private issuedProperty = "ClaimGrind.ApprovalIssued"
    let private authenticatedProperty = "ClaimGrind.ApprovalAuthenticated"

    let private cookieName (operation: Guid) =
        "__Host-ClaimGrindApproval." + operation.ToString "D"

    let private item name (properties: AuthenticationProperties) =
        match properties.Items.TryGetValue name with
        | true, value -> Option.ofObj value
        | _ -> None

    /// The handler returns these only through its protected state, so the browser and the provider can
    /// neither read nor change them.
    let request (operation: Guid) fingerprint =
        let properties = AuthenticationProperties()
        properties.Items[operationProperty] <- operation.ToString "D"
        properties.Items[fingerprintProperty] <- ApprovalFingerprint.text fingerprint
        properties

    let fingerprint properties = item fingerprintProperty properties

    let operation (properties: AuthenticationProperties | null) =
        properties
        |> Option.ofObj
        |> Option.bind (item operationProperty)
        |> Option.bind (fun value ->
            match Guid.TryParseExact(value, "D") with
            | true, id -> Some id
            | _ -> None)

    let private format (context: HttpContext) =
        context.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector
            Purpose
        |> PropertiesDataFormat

    let private seconds (value: DateTimeOffset) =
        value.ToUnixTimeSeconds().ToString CultureInfo.InvariantCulture

    let private instant name properties =
        item name properties
        |> Option.bind (fun value ->
            match Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, seconds when seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() ->
                Some(DateTimeOffset.FromUnixTimeSeconds seconds)
            | _ -> None)

    /// Keeps what the approving sign-in proved. One without an accepted method is kept as such, so
    /// that the writer can name the reason when it refuses the request.
    let keep (context: HttpContext) operation (approval: PresentedApproval) =
        let sealedProperties = AuthenticationProperties()

        match approval with
        | PresentedApproval.Verified approval ->
            let _, issuer, subject = PrincipalKey.parts approval.Person

            for name, value in
                [
                    fingerprintProperty, approval.Fingerprint
                    issuerProperty, issuer
                    subjectProperty, subject
                    issuedProperty, seconds approval.SignIn.IssuedAt
                    authenticatedProperty, seconds approval.SignIn.AuthenticatedAt
                ] do
                sealedProperties.Items[name] <- value
        | PresentedApproval.Missing
        | PresentedApproval.Unusable _ -> ()

        context.Response.Cookies.Append(
            cookieName operation,
            (format context).Protect sealedProperties,
            CookieOptions(
                Path = "/",
                Secure = true,
                HttpOnly = true,
                IsEssential = true,
                SameSite = SameSiteMode.Strict,
                MaxAge = Approvals.lifetime
            )
        )

    let presented (context: HttpContext) operation =
        match context.Request.Cookies.TryGetValue(cookieName operation) with
        | true, NonNull value ->
            match (format context).Unprotect value with
            | null -> PresentedApproval.Unusable ApprovalProblem.Unverified
            | properties when properties.Items.Count = 0 ->
                PresentedApproval.Unusable ApprovalProblem.SecondFactorMissing
            | properties ->
                match
                    item issuerProperty properties,
                    item subjectProperty properties,
                    fingerprint properties,
                    instant issuedProperty properties,
                    instant authenticatedProperty properties
                with
                | Some issuer, Some subject, Some fingerprint, Some issued, Some authenticated ->
                    match PrincipalKey.human issuer subject with
                    | Ok person ->
                        PresentedApproval.Verified
                            {
                                Person = person
                                Fingerprint = fingerprint
                                SignIn =
                                    {
                                        IssuedAt = issued
                                        AuthenticatedAt = authenticated
                                    }
                            }
                    | Error _ -> PresentedApproval.Unusable ApprovalProblem.Unverified
                | _ -> PresentedApproval.Unusable ApprovalProblem.Unverified
        | _ -> PresentedApproval.Missing
