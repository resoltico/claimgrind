namespace ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Application

open System.Threading
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

/// Early business input failures still belong to a current caller's authorized snapshot.
module internal RequestRefusals =
    let private current (services: ServiceContext) (tx: ReadTx) refusal =
        task {
            let! actor = ExecutionEnvironment.requester tx services.Principal

            return AccessView.inactiveRefusal actor |> Option.defaultValue refusal
        }

    let read (services: ServiceContext) (token: CancellationToken) refusal =
        task {
            if token.IsCancellationRequested then
                return Outcome.Failed CoreFault.StoreUnavailable
            else
                let! result =
                    services.Store.Read
                        {
                            Requester = services.RequesterResolved
                            CancellationToken = token
                            Work =
                                fun tx ->
                                    task {
                                        let! reason = current services tx refusal
                                        return Outcome.Rejected reason
                                    }
                        }

                return QueryResults.readResult result
        }

    let protectedRead services token refusal =
        task {
            let! outcome = read services token refusal
            return DisclosureRelease.safeOutcome outcome
        }

    let protectedLimit services token =
        protectedRead services token QueryResults.invalidLimitRefusal

    let write (services: ServiceContext) (token: CancellationToken) refusal =
        task {
            if token.IsCancellationRequested then
                return Error StoreFailure.Cancelled
            else
                return!
                    services.Store.Write
                        {
                            WriteOperation.RequiresEncryption = false
                            Requester = services.RequesterResolved
                            CancellationToken = token
                            Work =
                                fun tx ->
                                    task {
                                        let! reason = current services tx refusal
                                        return Verdict.Refuse reason
                                    }
                        }
        }

    let invalidLimit services token =
        read services token QueryResults.invalidLimitRefusal
