namespace ClaimGrind.Server

open System
open System.Collections.Generic
open System.IO

/// Which allowance a line written in full draws on. The groups are apart so that requests nobody
/// signed in for cannot use up the lines of signed-in people or of failures, and no signed-in
/// person can use up another's.
[<RequireQualifiedAccess>]
type internal LineGroup =
    /// Refused before anyone was authenticated: the first of its kind is written, the rest counted.
    | Refused
    | Anonymous
    | SignedIn of principalTag: string
    | Failure

/// What one counting line states.
type internal HeldLines =
    {
        Count: int64
        /// The people with the most held lines, each with their own count, largest first.
        Principals: (string * int64) list
        /// How many more people had lines held.
        OtherPrincipals: int
        /// Lines of signed-in people held after the minute's room for names was used up.
        Unattributed: int64
    }

[<NoEquality; NoComparison>]
type private Holding =
    {
        mutable Total: int64
        mutable Unnamed: int64
        People: Dictionary<string, int64>
        Render: HeldLines -> string
    }

/// Writes lines whose number a client controls, with a limit per minute that no client can move.
/// Lines of one kind beyond the limit are counted and written as one line when the minute ends.
/// A kind must be built from closed vocabularies or from the code, never from what a client sent:
/// that is what limits how many counting lines a minute can have.
/// Disposing the log writes the counts it still holds.
[<Sealed>]
type internal BoundedLog(clock: TimeProvider, writer: TextWriter) =
    let held = Dictionary<struct (bool * obj), Holding>()
    let kinds = Dictionary<struct (LineGroup * obj), int>()
    let groups = Dictionary<LineGroup, int>()
    let mutable signedIn = 0
    let mutable names = 0
    let gate = obj ()

    let count (values: Dictionary<'key, int>) key =
        match values.TryGetValue key with
        | true, value -> value
        | _ -> 0

    let allowed group kind =
        let ofKind = count kinds (struct (group, kind))

        match group with
        | LineGroup.Refused -> ofKind = 0
        | LineGroup.Anonymous
        | LineGroup.Failure ->
            ofKind < BoundedLog.PerKind && count groups group < BoundedLog.PerGroup
        | LineGroup.SignedIn _ ->
            ofKind < BoundedLog.PerPersonKind
            && count groups group < BoundedLog.PerPerson
            && signedIn < BoundedLog.PerSignedIn

    let spend group kind =
        kinds[struct (group, kind)] <- count kinds (struct (group, kind)) + 1
        groups[group] <- count groups group + 1

        if group.IsSignedIn then
            signedIn <- signedIn + 1

    let hold (group: LineGroup) kind render =
        let key = struct (group.IsSignedIn, kind)

        let holding =
            match held.TryGetValue key with
            | true, holding -> holding
            | _ ->
                let holding =
                    {
                        Total = 0L
                        Unnamed = 0L
                        People = Dictionary StringComparer.Ordinal
                        Render = render
                    }

                held[key] <- holding
                holding

        holding.Total <- holding.Total + 1L

        match group with
        | LineGroup.SignedIn tag ->
            match holding.People.TryGetValue tag with
            | true, earlier -> holding.People[tag] <- earlier + 1L
            | _ when names < BoundedLog.Names ->
                names <- names + 1
                holding.People[tag] <- 1L
            | _ -> holding.Unnamed <- holding.Unnamed + 1L
        | LineGroup.Refused
        | LineGroup.Anonymous
        | LineGroup.Failure -> ()

    let line holding =
        let listed =
            holding.People
            |> Seq.map (fun entry -> entry.Key, entry.Value)
            |> Seq.sortBy (fun (tag, count) -> struct (-count, tag))
            |> Seq.truncate BoundedLog.NamesPerLine
            |> Seq.toList

        holding.Render
            {
                Count = holding.Total
                Principals = listed
                OtherPrincipals = holding.People.Count - listed.Length
                Unattributed = holding.Unnamed
            }

    let write (text: string) =
        try
            writer.WriteLine text
        with _ ->
            ()

    let flush () =
        let ended =
            lock gate (fun () ->
                let ended = List.ofSeq held.Values
                held.Clear()
                kinds.Clear()
                groups.Clear()
                signedIn <- 0
                names <- 0
                ended)

        ended |> List.iter (line >> write)

    let timer =
        clock.CreateTimer(
            Threading.TimerCallback(fun _ -> flush ()),
            null,
            BoundedLog.Interval,
            BoundedLog.Interval
        )

    static member Interval = TimeSpan.FromMinutes 1.
    /// Lines of one kind written in full in one interval, without a sign-in or for failures.
    static member PerKind = 60
    /// Lines of one such group written in full in one interval.
    static member PerGroup = 300
    /// Lines of one kind written in full in one interval for one signed-in person.
    static member PerPersonKind = 20
    /// Lines written in full in one interval for one signed-in person.
    static member PerPerson = 60
    /// Lines written in full in one interval for all signed-in people together.
    static member PerSignedIn = 600
    /// Pairs of a person and a kind that one interval counts apart, which bounds the memory.
    static member Names = 5000
    static member NamesPerLine = 10

    /// Writes the line, or counts it. `counted` renders the line that states what was held back.
    member _.Write(group: LineGroup, kind: obj, line: string, counted: HeldLines -> string) =
        let full =
            lock gate (fun () ->
                let full = allowed group kind
                if full then spend group kind else hold group kind counted
                full)

        if full then
            write line

    interface IDisposable with
        member _.Dispose() =
            timer.Dispose()
            flush ()
