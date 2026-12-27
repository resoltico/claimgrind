module ClaimGrind.IntegrationTests.ProtocolMappingTests

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open Expecto
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Server
open ClaimGrind.Server.Composition
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.ApplicationFixtures

let private admitted result =
    result
    |> Result.defaultWith (fun _ -> failtest "Expected admitted synthetic request")

let private applicationExamples () =
    RequestInputs.values ()
    |> List.filter (fun (endpoint, _) ->
        endpoint.Id <> EndpointId.Host HostEndpoint.Session
        && endpoint.Id <> EndpointId.Host HostEndpoint.Logout)

// This is a server invariant, asserted independently from any client admission helper.
let private assertServerIdentity endpoint input reply =
    let memberValue name value =
        JsonValue.tryMember name value
        |> Option.defaultWith (fun () -> failtestf "Missing identity member %s" name)

    let guid name value =
        match memberValue name value with
        | JsonValue.String text -> Guid.Parse text
        | _ -> failtest "Expected a GUID identity"

    let outcome = memberValue "outcome" reply
    let kind = memberValue "kind" outcome

    let receiptIdentity expected =
        let receipt = memberValue "data" outcome

        Expect.equal
            (guid "operationId" receipt)
            expected
            "Receipt retains the requested operation id"

    match Api.identity endpoint with
    | EndpointId.Actor(ActorEndpoint.Operation OperationEndpoint.Preview)
    | EndpointId.Actor(ActorEndpoint.Operation OperationEndpoint.Execute) ->
        let expected = guid "operationId" input

        Expect.equal
            (guid "operationId" reply)
            expected
            "Reply echoes the requested operation id as data"

        if kind = JsonValue.String "ACCEPTED" || kind = JsonValue.String "ALREADY_ACCEPTED" then
            receiptIdentity expected
    | EndpointId.Actor(ActorEndpoint.Query QueryTaskId.OperationGet) when
        kind = JsonValue.String "ACCEPTED"
        ->
        let receipt =
            JsonValue.tryMember "receipt" (memberValue "data" outcome)
            |> Option.defaultWith (fun () -> failtest "Accepted lookup receipt")

        Expect.equal
            (JsonValue.tryMember "operationId" receipt)
            (Some(Codec.uuid.Write(guid "operationId" input)))
            "Lookup receipt identity"
    | EndpointId.Actor(ActorEndpoint.Query QueryTaskId.PeopleGrants) when
        kind = JsonValue.String "SUCCEEDED"
        ->
        let actor = memberValue "data" outcome |> memberValue "actor"

        Expect.equal
            (guid "actorId" actor)
            (guid "actorId" input)
            "Grant page retains its requested actor"
    | _ -> ()

let private mappedExamples () =
    async {
        let! _, fixture = fixture () |> Async.AwaitTask

        use _owned =
            { new System.IDisposable with
                member _.Dispose() = fixture.Dispose()
            }

        let! _ = caseWorker fixture |> Async.AwaitTask
        let actor = core fixture owner

        for endpoint, input in applicationExamples () do
            let actorEndpoint =
                match Api.identity endpoint with
                | EndpointId.Actor actor -> actor
                | _ -> failtest "Expected an actor endpoint"

            let prepared = (ApiRoutes.route actorEndpoint).Prepare input |> admitted

            let! reply =
                prepared.Invoke
                    Representation.Data
                    (ClaimGrind.Server.RouteRequester.Proven actor)
                    CancellationToken.None
                    ignore
                |> Async.AwaitTask

            Api.admitOutput endpoint reply.Wire |> admitted |> ignore

            let kind =
                JsonValue.tryMember "outcome" reply.Wire
                |> Option.bind (JsonValue.tryMember "kind")

            Expect.equal
                kind
                (Some(JsonValue.String(ReplyKind.token reply.Class)))
                "Typed classification agrees with the actual server outcome"

            assertServerIdentity endpoint input reply.Wire
    }

let private cancellationPolicy () =
    async {
        let! _, fixture = fixture () |> Async.AwaitTask

        use _owned =
            { new System.IDisposable with
                member _.Dispose() = fixture.Dispose()
            }

        let! _ = caseWorker fixture |> Async.AwaitTask
        let actor = core fixture owner

        let input = ((openRequest fixture 91 "MAPPING-001"))

        use cancellation = new CancellationTokenSource()
        cancellation.Cancel()

        let! preview =
            (Service.previewSubmission actor (input) (cancellation.Token))
            |> Async.AwaitTask

        Expect.equal
            preview.Outcome
            (Outcome.Failed CoreFault.StoreUnavailable)
            "Preview observes caller cancellation."

        let! execute =
            (Service.executeSubmission actor (input) (CancellationToken.None))
            |> Async.AwaitTask

        match execute.Outcome with
        | ExecuteResult.Accepted _ -> ()
        | _ -> failtest "An admitted mutation completes with the noncancelled dispatch token."

        Api.operationExecute.Output.Write(RepresentationReply.Data execute)
        |> Api.admitOutput (Api.tryFind "operation.execute" |> Option.get)
        |> admitted
        |> ignore
    }

[<Tests>]
let tests =
    testList
        "typed protocol mapping"
        [
            testCaseAsync
                "all published request examples cross the service and preserve server identity"
                (mappedExamples ())
            testCaseAsync
                "preview cancellation and an uncancelled mutation retain their completion paths"
                (cancellationPolicy ())
        ]
