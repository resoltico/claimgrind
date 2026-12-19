module internal ClaimGrind.IntegrationTests.SubmissionStorage

open System.Threading.Tasks
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

let private interceptWrites (store: IStore) intercept =
    { new IStore with
        member _.RecordDisclosure(event, token) = store.RecordDisclosure(event, token)

        member _.KeyAttachment attachment = store.KeyAttachment attachment
        member _.Context query = store.Context query

        member _.Read
            ({
                 ReadOperation.Work = work
                 CancellationToken = token
             })
            =
            store.Read(
                {
                    ReadOperation.Work = work
                    Requester = ignore
                    CancellationToken = token
                }
            )

        member _.Write
            ({
                 WriteOperation.RequiresEncryption = needsEncryption
                 WriteOperation.Work = work
                 CancellationToken = token
             })
            =
            task {
                do! intercept ()

                return!
                    store.Write(
                        {
                            WriteOperation.RequiresEncryption = needsEncryption
                            WriteOperation.Work = work
                            Requester = ignore
                            CancellationToken = token
                        }
                    )
            }
    }

/// Pauses before the writer starts its real head-locked transaction.
type Barrier(store: IStore) =
    let staged =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let released =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let intercept () =
        task {
            staged.TrySetResult() |> ignore
            do! released.Task
        }

    member _.Staged = staged.Task
    member _.Release() = released.TrySetResult() |> ignore
    member _.Store = interceptWrites store intercept
