namespace ClaimGrind.Application.ReadModel

open System
open System.Collections.Generic
open System.IO
open System.Text
open ClaimGrind.Application.Storage

/// The keyed operations the resident search needs. Tokens and sealed text never leave the process.
[<NoEquality; NoComparison>]
type internal ResidentKeys =
    {
        Token: byte array -> UInt128
        Seal: Guid -> byte array -> byte array
        Open: Guid -> byte array -> byte array
    }

module internal ResidentKeys =
    let ofCipher (cipher: InstallationCipher) =
        {
            Token = cipher.SearchToken
            Seal = fun owner plain -> cipher.SealResident(owner, plain)
            Open = fun owner envelope -> cipher.OpenResident(owner, envelope)
        }

/// Search keeps today's meaning: a document matches when one of its normalized texts contains the
/// normalized query, compared by Unicode scalar. Pieces of one, two and three scalars are indexed,
/// so a query of up to three scalars is exactly one piece and needs no confirmation; a longer
/// query's candidates hold all of its three-scalar pieces and are confirmed on the unsealed text.
module internal SearchPieces =
    [<Literal>]
    let Longest = 3

    let private scalars (text: string) =
        text.EnumerateRunes() |> Seq.map _.ToString() |> Array.ofSeq

    let private window (runes: string array) length =
        seq {
            for start in 0 .. runes.Length - length ->
                String.Concat(ReadOnlySpan<string>(runes, start, length))
        }

    /// Every distinct piece of one to three scalars of the text.
    let ofText (text: string) =
        let runes = scalars text

        seq {
            for length in 1..Longest do
                yield! window runes length
        }
        |> Seq.distinct

    /// The pieces that answer a query, and whether they answer it exactly.
    let ofQuery (query: string) =
        let runes = scalars query

        if runes.Length <= Longest then
            [ query ], true
        else
            window runes Longest |> Seq.distinct |> List.ofSeq, false

    let matches (query: string) (texts: string array) =
        texts
        |> Array.exists (fun text -> text.Contains(query, StringComparison.Ordinal))

/// What one bounded search request found.
[<Struct; NoEquality; NoComparison>]
type internal SearchPage =
    {
        Matches: int list
        LastExamined: int voption
        More: bool
    }

/// Keyed postings over sealed texts, one document per ordinal. A document's texts are sealed;
/// its postings are recomputed from them when it changes, so no per-document token list is kept.
[<Sealed>]
type internal SearchIndex(keys: ResidentKeys) =
    let postings = Dictionary<UInt128, List<int>>()
    let documents = List<byte array | null>()

    let tokenOf (piece: string) =
        keys.Token(Encoding.UTF8.GetBytes piece)

    let encode (texts: string array) =
        use stream = new MemoryStream()
        use writer = new BinaryWriter(stream, Encoding.UTF8)
        writer.Write texts.Length

        for text in texts do
            writer.Write text

        writer.Flush()
        stream.ToArray()

    let decode (bytes: byte array) =
        use reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8)
        Array.init (reader.ReadInt32()) (fun _ -> reader.ReadString())

    let tokens (texts: string array) =
        texts |> Seq.collect SearchPieces.ofText |> Seq.distinct |> Seq.map tokenOf

    let add ordinal token =
        match postings.TryGetValue token with
        | true, posting ->
            let at = posting.BinarySearch ordinal

            if at < 0 then
                posting.Insert(~~~at, ordinal)
        | false, _ -> postings.Add(token, List [ ordinal ])

    let remove ordinal token =
        match postings.TryGetValue token with
        | true, posting ->
            let at = posting.BinarySearch ordinal

            if at >= 0 then
                posting.RemoveAt at

            if posting.Count = 0 then
                postings.Remove token |> ignore
        | false, _ -> ()

    /// The document's texts, unsealed. Every confirmation goes through here.
    member _.Texts(ordinal: int, owner: Guid) =
        match documents[ordinal] with
        | null -> Array.empty
        | sealedTexts -> keys.Open owner sealedTexts |> decode

    /// Replaces the document's texts, absent ones left out; an empty array removes it from search.
    member this.Set(ordinal: int, owner: Guid, texts: string array) =
        while documents.Count <= ordinal do
            documents.Add null

        for token in tokens (this.Texts(ordinal, owner)) do
            remove ordinal token

        documents[ordinal] <-
            if Array.isEmpty texts then
                null
            else
                keys.Seal owner (encode texts)

        for token in tokens texts do
            add ordinal token

    /// Ordinals, ascending, that are visible and hold every piece of the query. Visibility is
    /// applied here, before any confirmation, count or page.
    member _.Candidates(query: string, visible: int -> bool) =
        let pieces, _ = SearchPieces.ofQuery query

        // An empty pattern matches every text, as LIKE '%%' does.
        if query.Length = 0 then
            Seq.init documents.Count id
            |> Seq.filter (fun ordinal -> not (isNull documents[ordinal]) && visible ordinal)
        else
            let lists = pieces |> List.map (fun piece -> postings.TryGetValue(tokenOf piece))

            if lists |> List.exists (fst >> not) then
                Seq.empty
            else
                match lists |> List.map snd |> List.sortBy _.Count with
                | [] -> Seq.empty
                | smallest :: others ->
                    smallest
                    |> Seq.filter (fun ordinal ->
                        visible ordinal
                        && others |> List.forall (fun posting -> posting.BinarySearch ordinal >= 0))

    /// Whether an ordinal is a candidate for the query, and how many candidates there are at most;
    /// absent when no document holds every piece. No text is unsealed.
    member _.Candidacy(query: string) =
        if query.Length = 0 then
            ValueSome(
                struct ((fun ordinal ->
                            ordinal < documents.Count && not (isNull documents[ordinal])),
                        documents.Count)
            )
        else
            let pieces, _ = SearchPieces.ofQuery query
            let lists = pieces |> List.map (fun piece -> postings.TryGetValue(tokenOf piece))

            if lists |> List.exists (fst >> not) then
                ValueNone
            else
                let lists = lists |> List.map snd |> List.sortBy _.Count

                ValueSome(
                    struct ((fun ordinal ->
                                lists
                                |> List.forall (fun posting -> posting.BinarySearch ordinal >= 0)),
                            lists.Head.Count)
                )

    /// Confirms candidates in the caller's order until the page holds `wanted` matches or `budget`
    /// texts have been unsealed. A query of up to three scalars is answered exactly and unseals
    /// nothing. The last examined candidate is where the next request resumes, after it; `More`
    /// says candidates remain, which a page that stopped at its budget may report with no match.
    member this.Confirm
        (query: string, ordered: int seq, owner: int -> Guid, wanted: int, budget: int)
        =
        let _, exact = SearchPieces.ofQuery query
        let matches = List<int>()
        let mutable unsealed = 0
        let mutable last = ValueNone
        let mutable more = false
        let mutable stopped = false
        use candidates = ordered.GetEnumerator()

        while not stopped do
            if matches.Count = wanted || (not exact && unsealed = budget) then
                more <- candidates.MoveNext()
                stopped <- true
            elif candidates.MoveNext() then
                let ordinal = candidates.Current
                last <- ValueSome ordinal

                let found =
                    exact
                    || (unsealed <- unsealed + 1
                        SearchPieces.matches query (this.Texts(ordinal, owner ordinal)))

                if found then
                    matches.Add ordinal
            else
                stopped <- true

        {
            Matches = List.ofSeq matches
            LastExamined = last
            More = more
        }

    /// Drops the spare capacity a bulk build leaves in each posting; later changes grow only the
    /// postings they touch.
    member _.TrimExcess() =
        for posting in postings.Values do
            posting.TrimExcess()

        documents.TrimExcess()

    member _.Postings = postings :> IReadOnlyDictionary<UInt128, List<int>>
    member _.Count = documents.Count
