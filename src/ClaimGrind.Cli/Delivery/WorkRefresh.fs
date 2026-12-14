namespace ClaimGrind.Cli

open System.Threading
open System.Threading.Tasks
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation

/// Detailed human output reads the current case after acceptance. The read never changes the receipt.
module internal WorkRefresh =
    let private target (reply: CliReply) =
        match reply.Frame.Result with
        | FrameResult.Reply value when value.Route.Id = Api.operationExecute.Id ->
            ServiceReply.value Api.operationExecute value
            |> Option.bind (fun reply ->
                match reply with
                | RepresentationReply.Human {
                                                Outcome = HumanExecuteResult.Accepted document | HumanExecuteResult.AlreadyAccepted document
                                            } ->
                    document.Links
                    |> List.tryPick (fun named ->
                        match named.Relation, named.Link with
                        | LinkRelation.OpenCase, Link.CaseGet request -> Some request
                        | _ -> None)
                | _ -> None)
        | _ -> None

    let run (exchange: Invocation -> CancellationToken -> Task<CliReply>) deliver reply token =
        task {
            match target reply with
            | None -> ()
            | Some parent ->
                let frame =
                    Frames.create Api.caseGet parent
                    |> Result.defaultWith (fun _ ->
                        invalidOp "A retained case identity is a valid work-refresh target.")

                let frame = Frames.withRepresentation Representation.Human frame
                let! current = exchange frame token
                deliver frame current
        }
