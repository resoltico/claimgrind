/// Cancels an administration command between two of its commits, as Ctrl-C can.
module ClaimGrind.IntegrationTests.BetweenCommits

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Expecto
open Npgsql
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage

/// Runs the command while `inspector` watches its server, a superuser session there. The command must
/// come to wait inside the statement that `waiting` matches, after its first commit; it is cancelled
/// there. Answers what the owner would be told.
let cancel (inspector: NpgsqlDataSource) waiting (command: CancellationToken -> Task<'result>) =
    task {
        use cancellation = new CancellationTokenSource()
        let commits = CommitWatch()

        let work =
            commits.Observe(fun () ->
                task {
                    try
                        let! _ = command cancellation.Token
                        return None
                    with error ->
                        return
                            Some(
                                Administration.ClassifyFailure(
                                    cancellation.IsCancellationRequested,
                                    commits,
                                    error
                                )
                            )
                })

        use! monitor = inspector.OpenConnectionAsync()
        let timer = Stopwatch.StartNew()
        let mutable seen = false

        while not seen && not work.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds 20. do
            let! rows =
                DatabaseSession.rows
                    monitor
                    "SELECT 1 FROM pg_stat_activity WHERE pid<>pg_backend_pid() AND state='active' AND wait_event_type IN ('Lock','Timeout') AND query LIKE $1"
                    [| box waiting |]
                    CancellationToken.None

            seen <- not rows.IsEmpty

            if not seen then
                do! Task.Delay 10

        cancellation.Cancel()
        let! outcome = work.WaitAsync(TimeSpan.FromSeconds 20.)
        Expect.isTrue seen $"The command waits in the statement after its first commit: %A{outcome}"
        return outcome
    }
