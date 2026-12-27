namespace ClaimGrind.Cli

open System
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation
open System.Net.Http
open System.Threading

module private RemoteTokenRequest =
    let acquire (configuration: RemoteConfiguration) (handler: HttpMessageHandler) cancelled =
        task {
            match configuration.Mode, configuration.SecretFile with
            | RemoteClientMode.Interactive, None ->
                return!
                    InteractiveAuthorization.obtain
                        handler
                        configuration.Issuer
                        configuration.ClientId
                        cancelled
            | RemoteClientMode.Automation, Some secret ->
                use client = new HttpClient(handler, false)
                client.Timeout <- TimeSpan.FromSeconds 20.
                client.MaxResponseContentBufferSize <- 65536L

                match! OidcClient.discover client configuration.Issuer cancelled with
                | Error reason -> return Error reason
                | Ok metadata ->
                    match Option.ofObj metadata.TokenEndpoint with
                    | None -> return Error AccessFailure.OidcMetadataInvalid
                    | Some address ->
                        return!
                            task {
                                let endpoint = Uri address

                                let! result =
                                    OAuthTokenClient.acquire
                                        client
                                        endpoint
                                        configuration.ClientId
                                        secret
                                        cancelled

                                return
                                    result
                                    |> Result.map (fun access ->
                                        AuthorizationGrant(access, None, endpoint, None))
                            }
            | _ -> return Error AccessFailure.OidcGrantInvalid
        }

module internal RequestApproval =
    /// Asks the signed-in person to approve one request, and returns the credential to send it with:
    /// the one it was asked for with may have ended meanwhile.
    let ask
        (configuration: RemoteConfiguration)
        (credentials: MemoryTokenSession)
        signIn
        client
        token
        (request: PrincipalKey -> ApprovalFingerprint option)
        (cancelled: CancellationToken)
        =
        task {
            let subject = credentials.Subject token

            let fingerprint =
                subject
                |> Option.bind (
                    PrincipalKey.human configuration.Issuer.AbsoluteUri >> Result.toOption
                )
                |> Option.bind request

            match fingerprint with
            | None -> return Error CliFailure.AuthenticationFailed
            | Some fingerprint ->
                match! signIn client fingerprint cancelled with
                | Error failure -> return Error(AccessFailure.reported failure)
                | Ok(approval: ApprovalToken) ->
                    match! credentials.Token cancelled with
                    | Error failure -> return Error(AccessFailure.reported failure)
                    // Another person's credential would send a request that nobody approved.
                    | Ok current when credentials.Subject current <> subject ->
                        return Error CliFailure.AuthenticationFailed
                    | Ok current -> return Ok(current, approval)
        }

/// Access and refresh tokens remain process-local and are discarded by the shell idle lock.
type RemoteAccessSession
    private (configuration: RemoteConfiguration, oidcTrust: RemoteTls, serviceTrust: RemoteTls) =
    let serviceClient = new HttpClient(serviceTrust.Handler, false)
    let transferClient = new HttpClient(serviceTrust.Handler, false)

    let credentials =
        new MemoryTokenSession(
            RemoteTokenRequest.acquire configuration oidcTrust.Handler,
            OAuthRefresh.run TimeProvider.System oidcTrust.Handler configuration.ClientId
        )

    do
        serviceClient.Timeout <- TimeSpan.FromSeconds 20.
        transferClient.Timeout <- AttachmentTransport.transferDeadline

    member internal _.Approve
        client
        (token: AccessToken, request: PrincipalKey -> ApprovalFingerprint option)
        (cancelled: CancellationToken)
        =
        RequestApproval.ask
            configuration
            credentials
            (InteractiveAuthorization.approve oidcTrust.Handler configuration.Issuer)
            client
            token
            request
            cancelled

    member _.Configuration = configuration
    member _.Client = serviceClient
    member internal _.TransferClient = transferClient
    member _.Token(cancelled: CancellationToken) = credentials.Token cancelled
    member internal _.IsCurrent(token: AccessToken) = credentials.IsCurrent token
    member internal _.DiscardTokens(cancelled: CancellationToken) = credentials.Discard cancelled

    interface IDisposable with
        member _.Dispose() =
            (credentials :> IDisposable).Dispose()
            serviceClient.Dispose()
            transferClient.Dispose()
            (oidcTrust :> IDisposable).Dispose()
            (serviceTrust :> IDisposable).Dispose()

    static member private ConfigurationFailure setting reason =
        match reason with
        | AccessFailure.TlsTrustRootUnavailable ->
            CliFailure.ConfigurationIssue(setting, ConfigurationIssue.TrustRootUnreadable)
        | AccessFailure.TlsTrustRootChangeable ->
            CliFailure.ConfigurationIssue(setting, ConfigurationIssue.TrustRootChangeable)
        | AccessFailure.TlsTrustRootInvalid ->
            CliFailure.ConfigurationIssue(setting, ConfigurationIssue.TrustRootInvalid)
        | AccessFailure.TlsTrustRootScopeInvalid ->
            CliFailure.ConfigurationIssue(
                setting,
                ConfigurationIssue.TrustRootRequiresLocalEndpoint
            )
        | _ -> CliFailure.Internal

    static member Open(configuration: RemoteConfiguration) =
        match RemoteTls.Create(configuration.OidcTrustRootFile, configuration.Issuer) with
        | Error reason ->
            Error(RemoteAccessSession.ConfigurationFailure CliSetting.OidcTrustRoot reason)
        | Ok oidcTrust ->
            match RemoteTls.Create(configuration.ServiceTrustRootFile, configuration.Service) with
            | Error reason ->
                (oidcTrust :> IDisposable).Dispose()
                Error(RemoteAccessSession.ConfigurationFailure CliSetting.ServiceTrustRoot reason)
            | Ok serviceTrust -> Ok(new RemoteAccessSession(configuration, oidcTrust, serviceTrust))
