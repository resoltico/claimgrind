module internal ClaimGrind.IntegrationTests.ApplicationFixtures

open ClaimGrind.TestSupport
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport.StoreFixtures

let instant = DateTimeOffset(2026, 9, 7, 12, 0, 0, TimeSpan.Zero)
let installation = Guid.Parse "90000000-0000-4000-8000-000000000001"

let owner =
    PrincipalKey.human "https://issuer.example/" "owner"
    |> Result.defaultWith (string >> failtest)

let calendar = ClaimGrind.Application.Storage.BusinessCalendar.resolve "Etc/UTC"

let fixture () =
    task {
        let! database = PostgresFixture.createFor owner
        return database, database.Fixture
    }

let run action =
    async {
        let! database, value = fixture () |> Async.AwaitTask

        try
            do! action database value |> Async.AwaitTask
        finally
            value.Dispose()
    }

let openRequest fixture n reference =
    request
        (fixture)
        (n)
        (reference)
        (0L)
        "case.open"
        (ClaimGrind.TestSupport.Submissions.fields (RegistrationInput.values (registration)))

/// A write can finish before another accepted change is observed by its caller.
type AfterCaseWriteStore(inner: IStore, afterWrite: unit -> Task<unit>) =
    let mutable reads = 0
    member _.ReadCalls = reads

    interface IStore with
        member _.RecordDisclosure(event, token) = inner.RecordDisclosure(event, token)

        member _.KeyAttachment attachment = inner.KeyAttachment attachment
        member _.Context query = inner.Context query

        member _.Read
            ({
                 ReadOperation.Work = work
                 CancellationToken = ct
             })
            =
            reads <- reads + 1

            inner.Read(
                {
                    ReadOperation.Work = work
                    Requester = ignore
                    CancellationToken = ct
                }
            )

        member _.Write
            ({
                 WriteOperation.RequiresEncryption = needsEncryption
                 WriteOperation.Work = work
                 CancellationToken = ct
             })
            =
            task {
                let! result =
                    inner.Write(
                        {
                            WriteOperation.RequiresEncryption = needsEncryption
                            WriteOperation.Work = work
                            Requester = ignore
                            CancellationToken = ct
                        }
                    )

                do! afterWrite ()
                return result
            }
