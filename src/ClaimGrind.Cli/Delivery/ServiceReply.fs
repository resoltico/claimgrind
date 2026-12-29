namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open ClaimGrind.Wire
open ClaimGrind.Application.Contracts
open ClaimGrind.Json

/// An admitted wire reply retains its endpoint-owned classification and original member order.
[<NoEquality; NoComparison>]
type ServiceReply =
    {
        Route: Route
        Wire: JsonValue
        Typed: IEndpointOutput
    }

    member this.Class = this.Typed.Class
    member this.Status = ApplicationReplyHttp.status this.Typed.Class this.Typed.Fault
    member this.Endpoint = this.Route.Id

module ReplyExitCode =
    let ofKind kind =
        match ChangeConsequence.reply kind |> snd with
        | ReplyDisposition.Completed -> ExitCode.Success
        | ReplyDisposition.Refused -> ExitCode.Rejected
        | ReplyDisposition.Failed -> ExitCode.Failed
        | ReplyDisposition.Unconfirmed -> ExitCode.OutcomeUnknown

module ServiceReply =
    let json (reply: ServiceReply) = reply.Wire
    let exitCode (reply: ServiceReply) = ReplyExitCode.ofKind reply.Class

    let value endpoint (reply: ServiceReply) =
        EndpointValues.tryOutput endpoint reply.Typed

    let read (route: Route) wire =
        route.ReadOutput wire
        |> Result.map (fun typed ->
            {
                Route = route
                Wire = wire
                Typed = typed
            })
