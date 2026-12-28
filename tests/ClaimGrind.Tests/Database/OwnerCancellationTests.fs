module ClaimGrind.Tests.OwnerCancellationTests

open System
open System.Threading.Tasks
open Expecto
open ClaimGrind.Server.Administration
open ShellTestClock

/// What docs/operating.md promises: "a cancelled command answers within half a second".
let private promised = TimeSpan.FromMilliseconds 500.

let private pending () =
    TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

let private started () =
    let clock = Clock()

    let stopped =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let work = pending ()

    let answer =
        Execution.answerWithin clock stopped.Task work.Task (fun () -> "abandoned")

    clock, stopped, work, answer

let private soon (task: Task<string>) = task.WaitAsync(TimeSpan.FromSeconds 5.)

[<Tests>]
let tests =
    testList
        "the answer of a cancelled owner command"
        [
            testTask "a command that never ends is answered once the bound has passed" {
                let clock, stopped, _, answer = started ()
                stopped.SetResult()
                do! clock.WhenTimer(1).WaitAsync(TimeSpan.FromSeconds 5.)
                clock.Advance(promised - TimeSpan.FromMilliseconds 1.)
                Expect.isFalse answer.IsCompleted "Its own cancellation has the whole bound"
                clock.Advance(TimeSpan.FromMilliseconds 1.)
                let! value = soon answer
                Expect.equal value "abandoned" "The process answers without the database"
            }
            testTask "a command that ends within the bound gives its own answer" {
                let clock, stopped, work, answer = started ()
                stopped.SetResult()
                do! clock.WhenTimer(1).WaitAsync(TimeSpan.FromSeconds 5.)
                clock.Advance(promised - TimeSpan.FromMilliseconds 1.)
                work.SetResult "ended"
                let! value = soon answer
                Expect.equal value "ended" "Nothing replaces a known outcome"
            }
            testTask "a command that nobody cancels has no bound" {
                let clock, _, work, answer = started ()
                clock.Advance(TimeSpan.FromHours 5.)
                Expect.isFalse answer.IsCompleted "A long command goes on"
                work.SetResult "ended"
                let! value = soon answer
                Expect.equal value "ended" "It gives its own answer"
            }
        ]
