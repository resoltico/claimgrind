namespace ClaimGrind.Server

open System
open System.Collections.Generic
open System.IO

/// Which allowance a line written in full draws on. The groups are apart so that requests nobody
/// signed in for cannot use up the lines of signed-in people or of failures.
[<RequireQualifiedAccess>]
type internal LineGroup =
    /// Refused before anyone was authenticated: the first of its kind is written, the rest counted.
    | Refused
    | Anonymous
    | SignedIn
    | Failure

/// Writes lines whose number a client controls, with a limit per minute that no client can move.
/// Lines of one kind beyond the limit are counted and written as one line when the minute ends.
/// A kind must be built from closed vocabularies or from the code, never from what a client sent:
/// that is what limits how many counting lines a minute can have.
/// Disposing the log writes the counts it still holds.
[<Sealed>]
type internal BoundedLog(clock: TimeProvider, writer: TextWriter) =
    let kinds = Dictionary<obj, struct (int64 * (int64 -> string))>()
    let written = Dictionary<struct (LineGroup * obj), int>()
    let groups = Dictionary<LineGroup, int>()
    let gate = obj ()

    let count (values: Dictionary<'key, int>) key =
        match values.TryGetValue key with
        | true, value -> value
        | _ -> 0

    let write (text: string) =
        try
            writer.WriteLine text
        with _ ->
            ()

    let flush () =
        let held =
            lock gate (fun () ->
                let held = [ for struct (count, line) in kinds.Values -> line count ]
                kinds.Clear()
                written.Clear()
                groups.Clear()
                held)

        held |> List.iter write

    let timer =
        clock.CreateTimer(
            Threading.TimerCallback(fun _ -> flush ()),
            null,
            BoundedLog.Interval,
            BoundedLog.Interval
        )

    static member Interval = TimeSpan.FromMinutes 1.
    /// Lines of one kind written in full in one interval, for every group except refusals.
    static member PerKind = 60
    /// Lines of one group written in full in one interval, for every group except refusals.
    static member PerGroup = 300

    /// Writes the line, or counts it. `counted` renders the line that states how many were held back.
    member _.Write(group, kind: obj, line: string, counted: int64 -> string) =
        let key = struct (group, kind)

        let full =
            lock gate (fun () ->
                let earlier = count written key

                let allowed =
                    match group with
                    | LineGroup.Refused -> earlier = 0
                    | LineGroup.Anonymous
                    | LineGroup.SignedIn
                    | LineGroup.Failure ->
                        earlier < BoundedLog.PerKind && count groups group < BoundedLog.PerGroup

                if allowed then
                    written[key] <- earlier + 1
                    groups[group] <- count groups group + 1
                else
                    let held =
                        match kinds.TryGetValue kind with
                        | true, struct (held, _) -> held
                        | _ -> 0L

                    kinds[kind] <- struct (held + 1L, counted)

                allowed)

        if full then
            write line

    interface IDisposable with
        member _.Dispose() =
            timer.Dispose()
            flush ()
