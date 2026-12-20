/// Growth gates for the fold: the work of one replayed entry, counted as bytes the fold allocates,
/// must not grow with the number of families or people already folded. Allocation is counted
/// rather than timed so the check is deterministic; a per-entry pass over every family or person
/// allocates in proportion to their number.
module ClaimGrind.Tests.FoldGrowthTests

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Execution
open ClaimGrind.RecordFormat
open ClaimGrind.Tests.FoldRecords

/// Records opening `families` cases after the owner, each with its own nonce.
let private openings families =
    let ownerRecord, start = owner ()
    let records = ResizeArray [ ownerRecord ]
    let mutable state = start

    for number in 2 .. families + 1 do
        let record, next =
            buildWithNonce
                uniqueNonce
                id
                state
                number
                principal
                "case.open"
                (Binding.CaseNew Revision.zero)
                (opening number)

        records.Add record
        state <- next

    records

/// Bytes Fold.append allocates per entry, over the last `sample` entries of a replay.
let private appendAllocation families sample =
    let records = openings families
    let mutable state = Fold.initial
    let mutable allocated = 0L

    for index in 0 .. records.Count - 1 do
        let before = GC.GetAllocatedBytesForCurrentThread()
        state <- Fold.append installation state records[index] |> required

        if index >= records.Count - sample then
            allocated <- allocated + (GC.GetAllocatedBytesForCurrentThread() - before)

    float allocated / float sample

/// A state holding the owner and `people` registered people.
let private people count =
    let _, start = owner ()
    let mutable state = start

    for number in 2 .. count + 1 do
        let _, next =
            buildWithNonce
                uniqueNonce
                id
                state
                number
                principal
                "people.register"
                (Binding.PeopleNew Revision.zero)
                (registration (sprintf "person-%d" number))

        state <- next

    state

/// Bytes one requester lookup allocates for a principal nobody holds, the case a scan pays most for.
let private requesterAllocation count =
    let state = people count

    let absent = PrincipalKey.human "https://issuer.example/" "nobody" |> required

    Fold.requester state absent |> ignore
    let calls = 1000
    let before = GC.GetAllocatedBytesForCurrentThread()

    for _ in 1..calls do
        Fold.requester state absent |> ignore

    float (GC.GetAllocatedBytesForCurrentThread() - before) / float calls

[<Tests>]
let tests =
    testList
        "fold growth"
        [
            testCase "a replayed entry's work does not grow with the families already folded"
            <| fun () ->
                // Persistent maps copy a logarithmic path per insert: 9 to 12 levels here.
                let small = appendAllocation 500 100
                let large = appendAllocation 4000 100

                Expect.isLessThan
                    (large / small)
                    1.5
                    $"Allocation per entry: {small:F0} B at 500 families, {large:F0} B at 4000"

            testCase "a requester lookup does not grow with the people already folded"
            <| fun () ->
                let small = requesterAllocation 50
                let large = requesterAllocation 400

                Expect.isLessThanOrEqual
                    large
                    (small + 64.0)
                    $"Allocation per lookup: {small:F0} B with 50 people, {large:F0} B with 400"
        ]
