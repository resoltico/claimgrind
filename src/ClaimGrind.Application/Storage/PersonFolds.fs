namespace ClaimGrind.Application.Storage

open System
open System.Collections.Generic
open System.Threading
open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates

/// A person folded from authenticated records up to one accepted change.
[<NoComparison; NoEquality>]
type internal PersonFold =
    {
        Revision: int64
        /// The hash of the ledger entry that made the last change. It covers the change, its
        /// operation and all earlier history, so equal hashes mean the same history.
        EntryHash: byte array
        Person: Person
        /// The latest sequence at which an authenticated change of this person carried grants.
        AuthorityVersion: int64
        /// The person's access from each ledger sequence at which it changed, newest first and
        /// without the profile, so that a later change is checked against its author's access
        /// at that point of the ledger, not today's.
        Standings: (int64 * ActorAccess) list
    }

/// Folded people kept in memory between transactions, by installation and person, up to an
/// estimated size. Accepted records are append-only, so a later change extends a kept fold.
/// Reaching the capacity empties the memory: refolding costs time, never correctness.
type internal PersonFolds(capacity: int64) =
    let sync = Lock()
    let folds = Dictionary<struct (Guid * Guid), PersonFold>()

    /// The revision that erased a profile. A read whose snapshot predates the erasure must not
    /// bring the erased profile back. Only this survives emptying; it holds no personal data.
    let erased = Dictionary<struct (Guid * Guid), int64>()
    let mutable size = 0L

    let forget key =
        match folds.TryGetValue key with
        | true, fold ->
            folds.Remove key |> ignore
            size <- size - PersonFolds.Weight fold
        | _ -> ()

    static let characters (value: string option) =
        2 * (value |> Option.map _.Length |> Option.defaultValue 0)

    /// An estimate of the bytes a fold holds, from above.
    static member Weight(fold: PersonFold) =
        let _, issuer, subject = PrincipalKey.parts fold.Person.Actor.Principal
        let profile = fold.Person.Actor.Profile

        int64 (
            1024
            + characters (Some issuer)
            + characters (Some subject)
            + characters (profile |> Option.map (_.DisplayName >> PartyName.format))
            + characters (profile |> Option.bind _.Contact |> Option.map ContactText.format)
            + characters (profile |> Option.bind _.DigestEmail |> Option.map EmailAddress.format)
            + 320 * fold.Person.Grants.Count
            + (fold.Standings
               |> List.sumBy (fun (_, access) -> 320 * (1 + access.Grants.Length)))
        )

    member _.Size = lock sync (fun () -> size)

    member _.Find key =
        lock sync (fun () ->
            match folds.TryGetValue key with
            | true, fold -> Some fold
            | _ -> None)

    /// Keeps a fold of committed history only.
    member _.Keep(key, fold: PersonFold) =
        lock sync (fun () ->
            forget key

            let current =
                match erased.TryGetValue key with
                | true, revision -> fold.Revision >= revision
                | _ -> true

            let weight = PersonFolds.Weight fold

            if current && weight <= capacity then
                if size + weight > capacity then
                    folds.Clear()
                    size <- 0L

                folds[key] <- fold
                size <- size + weight)

    member _.Forget key = lock sync (fun () -> forget key)

    /// Drops what was folded before the revision that erased the person's profile, for good.
    member _.Erase(key, revision: int64) =
        lock sync (fun () ->
            match erased.TryGetValue key with
            | true, known when known >= revision -> ()
            | _ -> erased[key] <- revision

            match folds.TryGetValue key with
            | true, fold when fold.Revision < revision -> forget key
            | _ -> ())
