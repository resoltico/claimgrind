namespace ClaimGrind.Server

open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Application


open System.Threading.Tasks
open Microsoft.AspNetCore.Antiforgery
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.Extensions.DependencyInjection
open ClaimGrind.Server.Composition

module internal ApiRoutes =
    let internal representation (context: HttpContext) =
        match context.Request.Headers.TryGetValue Representation.HeaderName with
        | true, values -> Some(values |> Seq.map string |> Seq.toList)
        | _ -> None
        |> Representation.select

    // This total endpoint-to-handler table has no nested decisions; keeping it exhaustive makes missing transport bindings compiler errors.
    let private bind =
        function
        | ActorEndpoint.Query QueryTaskId.CasePayments ->
            Route.protectedRead Api.casePayments PaymentsScreen.document Service.Disclosure.payments
        | ActorEndpoint.Query QueryTaskId.CaseNotes ->
            Route.protectedRead Api.caseNotes NotesScreen.document Service.Disclosure.notes
        | ActorEndpoint.Query QueryTaskId.CaseAttachments ->
            Route.protectedRead
                Api.caseAttachments
                AttachmentsScreen.document
                Service.Disclosure.caseAttachments
        | ActorEndpoint.Query QueryTaskId.ReminderGet ->
            Route.protectedRead Api.reminder ReminderScreen.document Service.Disclosure.reminder
        | ActorEndpoint.Query QueryTaskId.ReminderList ->
            Route.protectedReadWithInput
                Api.reminders
                ReminderListScreen.document
                Service.Disclosure.reminders
        | ActorEndpoint.Query QueryTaskId.CaseTimeline ->
            Route.protectedReadUsing
                Api.caseTimeline
                (fun input -> TimelineScreen.document input.AfterCursor)
                (function
                 | Representation.Human -> Service.Disclosure.activity
                 | Representation.Data -> Service.Disclosure.timeline)
        | ActorEndpoint.Query QueryTaskId.Context ->
            Route.protectedRead Api.context ContextScreen.document Service.Disclosure.context
        | ActorEndpoint.Query QueryTaskId.CaseGet ->
            Route.protectedRead Api.caseGet HumanCaseDocument.ofCore Service.Disclosure.get
        | ActorEndpoint.Query QueryTaskId.CaseParties ->
            Route.protectedRead Api.caseParties PartiesScreen.document Service.Disclosure.parties
        | ActorEndpoint.Query QueryTaskId.CaseAssignees ->
            Route.protectedRead
                Api.caseAssignees
                AssigneesScreen.document
                Service.Disclosure.assignees
        | ActorEndpoint.Query QueryTaskId.CaseList ->
            Route.protectedReadWithInput
                Api.caseList
                (fun (input: CaseListRequest) -> CaseListScreen.document input.Filter)
                Service.Disclosure.list
        | ActorEndpoint.Query QueryTaskId.CaseSummary ->
            Route.protectedRead
                Api.caseSummary
                CaseTotalsScreen.document
                Service.Disclosure.caseSummary
        | ActorEndpoint.Query QueryTaskId.WorkViews ->
            Route.protectedReadWithInput
                Api.workViews
                WorkViewsScreen.document
                Service.Disclosure.workViews
        | ActorEndpoint.Query QueryTaskId.OperationGet ->
            Route.protectedReply
                Api.operationGet
                Service.Disclosure.unavailableLookup
                (fun _ reply -> HumanReplies.lookup reply)
                Service.Disclosure.operationGet
        | ActorEndpoint.Query QueryTaskId.PeopleList ->
            Route.protectedRead Api.peopleList PeopleScreen.document Service.Disclosure.actors
        | ActorEndpoint.Query QueryTaskId.PeopleGrants ->
            Route.protectedRead Api.peopleGrants PersonScreen.document Service.Disclosure.grants
        | ActorEndpoint.Query QueryTaskId.PeopleHistory ->
            Route.protectedRead
                Api.peopleHistory
                AccessHistoryScreen.document
                Service.Disclosure.peopleHistory
        | ActorEndpoint.Query QueryTaskId.PeopleRequests ->
            Route.protectedRead
                Api.peopleRequests
                AccessRequestsScreen.document
                Service.Disclosure.accessRequests
        | ActorEndpoint.Query QueryTaskId.DisclosureTrail ->
            Route.protectedRead
                Api.disclosureTrail
                DisclosureTrailScreen.document
                Service.Disclosure.disclosureTrail
        | ActorEndpoint.Command CommandTaskId.RequestAccess ->
            Route.representedRead
                Api.peopleRequestsSubmit
                AccessRequestsScreen.submittedDocument
                Service.requestAccess
        | ActorEndpoint.Command CommandTaskId.DismissAccessRequest ->
            Route.representedRead
                Api.peopleRequestsDismiss
                AccessRequestsScreen.dismissedDocument
                Service.dismissAccessRequest
        | ActorEndpoint.Command CommandTaskId.TerminateOwnSessions ->
            Route.protectedReply
                Api.terminateOwnSessions
                (fun _ -> Service.Disclosure.unavailableTermination ())
                (fun _ -> HumanReplies.sessionTermination)
                Service.Disclosure.terminateOwnSessions
        | ActorEndpoint.Command CommandTaskId.TerminatePersonSessions ->
            Route.protectedReply
                Api.terminatePersonSessions
                (fun _ -> Service.Disclosure.unavailableTermination ())
                (fun _ -> HumanReplies.sessionTermination)
                Service.Disclosure.terminatePersonSessions
        | ActorEndpoint.Operation OperationEndpoint.Preview ->
            Route.protectedReply
                Api.operationPreview
                Service.Disclosure.unavailablePreview
                HumanReplies.previewSubmission
                Service.Disclosure.previewSubmission
        | ActorEndpoint.Operation OperationEndpoint.Execute ->
            Route.protectedReply
                Api.operationExecute
                Service.Disclosure.unavailableExecute
                (fun _ reply -> HumanReplies.execute reply)
                Service.Disclosure.executeSubmission

    let private requiresDisclosure =
        function
        | ActorEndpoint.Command(CommandTaskId.RequestAccess | CommandTaskId.DismissAccessRequest) ->
            false
        | ActorEndpoint.Command(CommandTaskId.TerminateOwnSessions | CommandTaskId.TerminatePersonSessions)
        | ActorEndpoint.Query _
        | ActorEndpoint.Operation _ -> true

    let internal requireClassification endpoint (route: ClaimGrind.Server.Route) =
        if
            route.Description.Id <> EndpointId.Actor endpoint
            || route.Protected <> requiresDisclosure endpoint
        then
            invalidOp "An actor route does not match its disclosure classification."

        route

    let route endpoint =
        bind endpoint |> requireClassification endpoint

    let handshake (context: HttpContext) =
        match context.Request.Headers.TryGetValue "ClaimGrind-Contract" with
        | true, values when values.Count = 1 -> string values[0] = ContractIdentity.value
        | _ -> false

    let internal withoutRepresentation (context: HttpContext) =
        not (context.Request.Headers.ContainsKey Representation.HeaderName)

    let private methods =
        ApiRouting.routes
        |> List.map (fun (path, method, _) -> path, method.Method)
        |> Map.ofList

    let ingress (context: HttpContext) (next: RequestDelegate) : Task =
        task {
            if context.Request.Path.StartsWithSegments(PathString "/api") then
                let exactPath =
                    if RequestTarget.canonical context then
                        Option.ofObj context.Request.Path.Value
                    else
                        None

                match exactPath |> Option.bind (fun path -> Map.tryFind path methods) with
                | Some method when context.Request.Method = method -> do! next.Invoke context
                | Some method ->
                    do! (RouteSupport.methodRejected context method []).ExecuteAsync context
                | None ->
                    do!
                        (RouteSupport.hostFailure context HostFailureReason.EndpointMissing)
                            .ExecuteAsync
                            context
            else
                do! next.Invoke context
        }

    let internal admitPrincipal (context: HttpContext) principal =
        let tags = context.RequestServices.GetRequiredService<PrincipalTagger>()
        RequestLog.principal (tags.Tag(AuthenticatedPrincipals.key principal)) context
        let requests = context.RequestServices.GetRequiredService<InFlightRequests>()

        match requests.TryAcquire(AuthenticatedPrincipals.key principal) with
        | Some lease ->
            context.Response.RegisterForDispose lease
            Ok principal
        | None -> Error GateFailure.AdmissionRejected

    let internal admitPost
        verify
        maximumBytes
        (configuration: WriterConfiguration)
        (context: HttpContext)
        =
        task {
            match configuration.Oidc with
            | None -> return Error GateFailure.SignInUnavailable
            | Some oidc ->
                let antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>()

                let verifyPrincipal () =
                    task {
                        match!
                            verify oidc configuration.Binding maximumBytes antiforgery context
                        with
                        | Error GateFailure.BodyTooLarge ->
                            // The transport shape already refused and cannot enter the handler.
                            // Verify the credential before spending the bounded discard budget.
                            let! authenticated =
                                RequestGate.authenticateOversized oidc antiforgery context

                            return
                                authenticated
                                |> Result.map (fun principal -> principal, true)
                                |> Result.mapError (fun _ -> GateFailure.BodyTooLarge)
                        | result -> return result |> Result.map (fun principal -> principal, false)
                    }

                let! verified =
                    if RequestGate.credentialMode context = CredentialMode.Bearer then
                        task {
                            let budget =
                                context.RequestServices.GetRequiredService<AuthenticationAdmission>()

                            let! admitted = budget.Run(context, fun _ -> verifyPrincipal ())

                            return
                                admitted
                                |> Option.defaultValue (Error GateFailure.AdmissionRejected)
                        }
                    else
                        verifyPrincipal ()

                match
                    verified
                    |> Result.bind (fun (principal, oversized) ->
                        admitPrincipal context principal
                        |> Result.map (fun admitted -> admitted, oversized))
                with
                | Ok(_, true) ->
                    do! HttpBody.drainOversizedRequest context
                    return Error GateFailure.BodyTooLarge
                | Ok(principal, false) -> return Ok principal
                | Error failure -> return Error failure
        }

    let internal admit (configuration: WriterConfiguration) context =
        admitPost RequestGate.actorPost Limits.MaximumRequestBytes configuration context

    let private workload endpoint =
        if Api.effect endpoint = EndpointEffect.Read then
            RequestWorkload.Read
        else
            RequestWorkload.Write

    let private input (handler: ClaimGrind.Server.Route) (context: HttpContext) =
        task {
            match! HttpBody.readRequest Limits.MaximumRequestBytes context with
            | Error problem -> return Error(RouteSupport.inputFailure context problem)
            | Ok bytes ->
                match StrictJson.readClassified Limits.MaximumRequestBytes bytes with
                | Error problem -> return Error(RouteSupport.malformedJson context problem)
                | Ok value ->
                    match handler.Prepare value with
                    | Error problem ->
                        return Error(RouteSupport.invalidStructure context value problem)
                    | Ok _ when context.RequestAborted.IsCancellationRequested ->
                        return Error(RouteSupport.inputFailure context BodyProblem.BodyCancelled)
                    | Ok prepared -> return Ok(prepared, int64 bytes.Length)
        }

    let internal installationBinding (context: HttpContext) =
        match context.Request.Headers.TryGetValue "ClaimGrind-Installation" with
        | true, values when values.Count = 1 ->
            Codec.uuid.Read "$.installation" (JsonValue.String(string values[0]))
            |> Result.toOption
            |> Option.filter ((<>) System.Guid.Empty)

        | _ -> None

    let private phaseAdmission (admission: PrincipalAdmission) principal workload token =
        task {
            let! acquired = admission.Acquire(principal, workload, token)

            match acquired with
            | None -> return raise (WorkloadAdmissionRejectedException())
            | Some lease -> return lease
        }

    let handle (handler: ClaimGrind.Server.Route) configuration withActor (context: HttpContext) =
        let endpoint = handler.Description

        let phasedLookup =
            endpoint.Id = EndpointId.Actor(ActorEndpoint.Query QueryTaskId.OperationGet)

        task {
            HttpHeaders.noStore context

            let selection = representation context
            let binding = installationBinding context

            let requiresBinding =
                Api.requiresInstallation endpoint
                || context.Request.Headers.ContainsKey "ClaimGrind-Installation"

            match selection with
            | _ when not (handshake context) ->
                return RouteSupport.hostFailure context HostFailureReason.ContractMismatch
            | Error() -> return RouteSupport.headerProblem context HostInputHeader.Representation
            | Ok _ when requiresBinding && binding.IsNone ->
                return RouteSupport.headerProblem context HostInputHeader.Installation
            | Ok representation ->
                match! admit configuration context with
                | Error reason -> return RouteSupport.gateFailure context reason
                | Ok principal ->
                    match! input handler context with
                    | Error result -> return result
                    | Ok(prepared, requestBytes) ->
                        prepared.OperationId
                        |> Option.iter (fun id -> RequestLog.operation id context)

                        let admission =
                            context.RequestServices.GetRequiredService<PrincipalAdmission>()

                        let principalKey = AuthenticatedPrincipals.key principal

                        let! lease =
                            if phasedLookup then
                                Task.FromResult(Some(AdmissionLease.once ignore))
                            else
                                admission.Acquire(
                                    principalKey,
                                    workload endpoint,
                                    context.RequestAborted
                                )

                        match lease with
                        | None ->
                            return RouteSupport.hostFailure context HostFailureReason.RateLimited
                        | Some lease ->
                            try
                                context.RequestServices.GetRequiredService<RequestCapacity>().Own
                                    lease
                            with error ->
                                lease.Dispose()
                                raise error

                            let cancellation =
                                if Api.effect endpoint = EndpointEffect.Read then
                                    context.RequestAborted
                                else
                                    System.Threading.CancellationToken.None

                            // The write permit is held, so a change refused before this costs nothing.
                            let charge () =
                                if Api.effect endpoint = EndpointEffect.LedgerExecution then
                                    context.RequestServices
                                        .GetRequiredService<ChangeBudget>()
                                        .TryCharge(principalKey, requestBytes)
                                else
                                    Ok()

                            let! result =
                                withActor principalKey context.RequestAborted (fun core ->
                                    task {
                                        if
                                            requiresBinding
                                            && not (
                                                binding
                                                |> Option.exists (Service.matchesInstallation core)
                                            )
                                        then
                                            return
                                                Error(
                                                    RouteSupport.hostFailure
                                                        context
                                                        HostFailureReason.InstallationMismatch
                                                )
                                        else
                                            let core =
                                                AuthenticatedPrincipals.serviceContext
                                                    principal
                                                    core

                                            let core =
                                                if phasedLookup then
                                                    core
                                                    |> Service.withReadAdmission (
                                                        phaseAdmission
                                                            admission
                                                            principalKey
                                                            RequestWorkload.Read
                                                    )
                                                    |> Service.withWriteAdmission (
                                                        phaseAdmission
                                                            admission
                                                            principalKey
                                                            RequestWorkload.Write
                                                    )
                                                else
                                                    core

                                            let core =
                                                if Api.effect endpoint = EndpointEffect.Read then
                                                    Service.withReadCancellation
                                                        context.RequestAborted
                                                        core
                                                else
                                                    core

                                            match charge () with
                                            | Error seconds ->
                                                return
                                                    Error(
                                                        RouteSupport.rateLimitedFor context seconds
                                                    )
                                            | Ok() ->
                                                try
                                                    RouteSupport.markDispatched context

                                                    let! reply =
                                                        prepared.Invoke
                                                            representation
                                                            (Some core)
                                                            cancellation
                                                            (fun () ->
                                                                RouteSupport.markCompleted context)

                                                    return Ok reply
                                                with :? WorkloadAdmissionRejectedException ->
                                                    return
                                                        Error(
                                                            RouteSupport.hostFailure
                                                                context
                                                                HostFailureReason.RateLimited
                                                        )
                                    })

                            match result with
                            | Ok(Error refusal) -> return refusal
                            | Ok(Ok reply) -> return RouteSupport.actorReply reply context
                            | Error refusal -> return RouteSupport.actorAdmission context refusal
        }
