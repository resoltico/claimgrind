namespace ClaimGrind.Server

open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System.Threading
open System.Threading.Tasks
open ClaimGrind.Json

/// The host writes one explicit media body; CSV success never enters a JSON codec.
[<RequireQualifiedAccess; NoComparison>]
type RouteBody =
    | Json of ClassifiedReply
    | Csv of Released<ReleasedExport> * filename: string * installation: System.Guid
    | Attachment of AttachmentTransfer * Released<AttachmentContent> * installation: System.Guid

[<NoComparison>]
type RouteReply =
    {
        Response: RouteBody
    }

    member this.Wire =
        match this.Response with
        | RouteBody.Json value -> value.Wire
        | RouteBody.Csv _
        | RouteBody.Attachment _ -> invalidOp "Binary transfers have no JSON representation."

    member this.Class =
        match this.Response with
        | RouteBody.Json value -> value.Class
        | RouteBody.Csv _
        | RouteBody.Attachment _ -> ReplyKind.Succeeded

/// For whom a route runs: a proven requester's service, or a person whose sign-in stated no accepted
/// method, for whom no service exists.
[<RequireQualifiedAccess; NoEquality; NoComparison>]
type RouteRequester =
    | Proven of ServiceContext
    | Unproven

[<NoEquality; NoComparison>]
type PreparedRoute =
    {
        OperationId: System.Guid option
        Invoke:
            Representation
                -> RouteRequester
                -> CancellationToken
                -> (unit -> unit)
                -> Task<RouteReply>
    }

[<NoEquality; NoComparison>]
type Route =
    private
        {
            EndpointDescription: ClaimGrind.Wire.Route
            RequiresDisclosure: bool
            PrepareRequest: JsonValue -> Result<PreparedRoute, Problem>
        }

    member this.Description = this.EndpointDescription
    member this.Protected = this.RequiresDisclosure
    member this.Prepare value = this.PrepareRequest value

module Route =
    let internal prepare (endpoint: Endpoint<'input, 'output>) invoke : Route =
        {
            EndpointDescription = ClaimGrind.Wire.Route.describe endpoint
            RequiresDisclosure = false
            PrepareRequest =
                fun value ->
                    endpoint.Input.Validate "$" value
                    |> Result.bind (fun () -> endpoint.Input.Read "$" value)
                    |> Result.map (fun input ->
                        {
                            OperationId =
                                endpoint.Correlation |> Option.map (fun echo -> echo.Request input)
                            Invoke = invoke input
                        })
        }

    /// Select a declared projection before paging when its rows differ by representation.
    let private representedUsing
        (endpoint: Endpoint<'input, RepresentationReply<'human, 'data>>)
        (unproven: 'input -> 'data)
        (describe: 'input -> 'data -> 'human)
        (invoke: Representation -> ServiceContext -> 'input -> CancellationToken -> Task<'data>)
        =
        prepare endpoint (fun input representation requester cancellation completed ->
            task {
                let! outcome =
                    match requester with
                    | RouteRequester.Proven services ->
                        invoke representation services input cancellation
                    | RouteRequester.Unproven -> Task.FromResult(unproven input)

                // Completion belongs to the use case, before presentation or encoding can fail.
                completed ()

                let reply =
                    match representation with
                    | Representation.Human -> RepresentationReply.Human(describe input outcome)
                    | Representation.Data -> RepresentationReply.Data outcome

                return
                    {
                        Response = RouteBody.Json(Endpoint.reply endpoint reply)
                    }
            })

    let represented endpoint unproven describe invoke =
        representedUsing endpoint unproven describe (fun _ -> invoke)

    let representedReadWithInput endpoint describe invoke =
        represented
            endpoint
            (fun _ -> (Service.Disclosure.unprovenRead ()).Value)
            (fun input outcome -> HumanReplies.read (describe input) outcome)
            invoke

    let representedRead endpoint describe invoke =
        representedReadWithInput endpoint (fun _ -> describe) invoke


    let private protectedUsing
        endpoint
        (unproven: 'input -> Released<'data>)
        describe
        (invoke:
            Representation -> ServiceContext -> 'input -> CancellationToken -> Task<Released<'data>>)
        =
        let route =
            representedUsing
                endpoint
                (fun input -> (unproven input).Value)
                describe
                (fun representation context input token ->
                    task {
                        let! reply = invoke representation context input token
                        return reply.Value
                    })

        { route with RequiresDisclosure = true }

    let protectedReply endpoint unproven describe invoke =
        protectedUsing endpoint unproven describe (fun _ -> invoke)

    let protectedReadUsing endpoint describe invoke =
        protectedUsing
            endpoint
            (fun _ -> Service.Disclosure.unprovenRead ())
            (fun input outcome -> HumanReplies.read (describe input) outcome)
            invoke

    let protectedReadWithInput endpoint describe invoke =
        protectedReadUsing endpoint describe (fun _ -> invoke)

    let protectedRead endpoint describe invoke =
        protectedReadWithInput endpoint (fun _ -> describe) invoke
