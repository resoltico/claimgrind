namespace ClaimGrind.Application.ReadModel

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open System.Threading.Tasks
open System.IO
open System.Text
open ClaimGrind.Application.Storage

/// The keyed operations the resident search needs. Tokens and sealed text never leave the process.
[<NoEquality; NoComparison>]
type internal ResidentKeys =
    {
        Tokens: unit -> SearchTokens
        Seal: Guid -> byte array -> byte array
        Open: Guid -> byte array -> byte array
    }

module internal ResidentKeys =
    let ofCipher (cipher: InstallationCipher) =
        {
            Tokens = cipher.SearchTokens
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

    /// Compares slices of one encoded text by their bytes.
    [<Sealed>]
    type private SliceComparer(bytes: byte array) =
        interface IEqualityComparer<struct (int * int)> with
            member _.Equals(struct (left, leftCount), struct (right, rightCount)) =
                MemoryExtensions.SequenceEqual(
                    ReadOnlySpan<byte>(bytes, left, leftCount),
                    ReadOnlySpan<byte>(bytes, right, rightCount)
                )

            member _.GetHashCode(struct (first, count)) =
                let mutable hash = HashCode()
                hash.AddBytes(ReadOnlySpan<byte>(bytes, first, count))
                hash.ToHashCode()

    /// The distinct tokens of every piece `ofText` gives, hashed from one UTF-8 encoding of each
    /// text, with no string per piece.
    let tokens (searchTokens: SearchTokens) (texts: string array) =
        let distinct = HashSet<UInt128>()

        for text in texts do
            let bytes = Array.zeroCreate<byte>(Encoding.UTF8.GetMaxByteCount text.Length)
            let starts = List<int>()
            let mutable length = 0

            for rune in text.EnumerateRunes() do
                starts.Add length

                length <-
                    length + rune.EncodeToUtf8(Span<byte>(bytes, length, bytes.Length - length))

            starts.Add length
            let runes = starts.Count - 1
            // A piece that recurs in the text is hashed once.
            let seen = HashSet<struct (int * int)>(SliceComparer bytes)

            for size in 1..Longest do
                for start in 0 .. runes - size do
                    let first = starts[start]
                    let count = starts[start + size] - first

                    if seen.Add(struct (first, count)) then
                        distinct.Add(searchTokens.Token(ReadOnlySpan<byte>(bytes, first, count)))
                        |> ignore

        Seq.toArray distinct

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

/// A sorted set of ordinals stored compactly: blocks of up to `BlockLimit` ordinals, each block's
/// first ordinal kept in a head array for lookup and the rest as unsigned LEB128 gaps. Membership
/// is a binary search over the heads and a scan of one block; a change re-encodes one block, and
/// an ordinal past the last one, as a bulk build adds them, is appended without decoding.
[<Sealed>]
type internal Posting() =
    static let BlockLimit = 256

    let mutable heads: int array = Array.zeroCreate 1
    let mutable counts: int array = Array.zeroCreate 1
    let mutable lengths: int array = Array.zeroCreate 1
    let mutable blocks: byte array array = Array.create 1 Array.empty
    let mutable blockCount = 0
    let mutable count = 0
    let mutable last = -1

    static let write (target: byref<byte array>) (length: int) (gap: uint32) =
        let mutable gap = gap
        let mutable at = length

        if target.Length - at < 5 then
            Array.Resize(&target, max 16 (target.Length * 2))

        while gap >= 0x80u do
            target[at] <- byte (gap ||| 0x80u)
            gap <- gap >>> 7
            at <- at + 1

        target[at] <- byte gap
        at + 1

    /// Reads the gap at `at` and returns it with the next position.
    static let read (bytes: byte array) (at: int) =
        let mutable at = at
        let mutable gap = 0u
        let mutable shift = 0
        let mutable reading = true

        while reading do
            let value = bytes[at]
            at <- at + 1
            gap <- gap ||| (uint32 (value &&& 0x7Fuy) <<< shift)
            shift <- shift + 7
            reading <- value &&& 0x80uy <> 0uy

        struct (int gap, at)

    /// The block's ordinals, its head first.
    let decode block =
        let bytes = blocks[block]
        let result = List<int>(counts[block])
        let mutable current = heads[block]
        result.Add current
        let mutable at = 0

        while at < lengths[block] do
            let struct (gap, next) = read bytes at
            current <- current + gap
            at <- next
            result.Add current

        result

    /// The last block whose head is at most the ordinal, or the first block.
    let locate ordinal =
        let mutable low = 0
        let mutable high = blockCount - 1

        while low < high do
            let middle = low + (high - low + 1) / 2

            if heads[middle] <= ordinal then
                low <- middle
            else
                high <- middle - 1

        low

    let store block (ordinals: List<int>) =
        let mutable bytes = Array.zeroCreate<byte>(ordinals.Count * 2)
        let mutable length = 0

        for index in 1 .. ordinals.Count - 1 do
            length <- write &bytes length (uint32 (ordinals[index] - ordinals[index - 1]))

        Array.Resize(&bytes, length)
        heads[block] <- ordinals[0]
        counts[block] <- ordinals.Count
        lengths[block] <- length
        blocks[block] <- bytes

    let insertBlock at =
        if blockCount = heads.Length then
            let size = heads.Length * 2
            Array.Resize(&heads, size)
            Array.Resize(&counts, size)
            Array.Resize(&lengths, size)
            Array.Resize(&blocks, size)

        for array in [ heads; counts; lengths ] do
            Array.Copy(array, at, array, at + 1, blockCount - at)

        Array.Copy(blocks, at, blocks, at + 1, blockCount - at)
        blockCount <- blockCount + 1

    let removeBlock at =
        for array in [ heads; counts; lengths ] do
            Array.Copy(array, at + 1, array, at, blockCount - at - 1)

        Array.Copy(blocks, at + 1, blocks, at, blockCount - at - 1)
        blockCount <- blockCount - 1
        blocks[blockCount] <- Array.empty

    let refreshLast () =
        last <-
            if blockCount = 0 then
                -1
            else
                let ordinals = decode (blockCount - 1)
                ordinals[ordinals.Count - 1]

    member _.Count = count

    /// Scans one block's gaps without allocating.
    member _.Contains(ordinal: int) =
        if count = 0 || ordinal < heads[0] || ordinal > last then
            false
        else
            let block = locate ordinal
            let bytes = blocks[block]
            let mutable current = heads[block]
            let mutable at = 0

            while current < ordinal && at < lengths[block] do
                let struct (gap, next) = read bytes at
                current <- current + gap
                at <- next

            current = ordinal

    /// Adds the ordinal; false when it was already present.
    member _.Add(ordinal: int) =
        if count = 0 || ordinal > last then
            let tail = blockCount - 1

            if count = 0 || counts[tail] = BlockLimit then
                insertBlock blockCount
                heads[blockCount - 1] <- ordinal
                counts[blockCount - 1] <- 1
                lengths[blockCount - 1] <- 0
                blocks[blockCount - 1] <- Array.empty
            else
                lengths[tail] <- write &blocks[tail] lengths[tail] (uint32 (ordinal - last))
                counts[tail] <- counts[tail] + 1

            last <- ordinal
            count <- count + 1
            true
        else
            let block = locate ordinal
            let ordinals = decode block
            let at = ordinals.BinarySearch ordinal

            if at >= 0 then
                false
            else
                ordinals.Insert(~~~at, ordinal)
                count <- count + 1

                if ordinals.Count > BlockLimit then
                    let half = ordinals.Count / 2
                    insertBlock (block + 1)
                    store block (ordinals.GetRange(0, half))
                    store (block + 1) (ordinals.GetRange(half, ordinals.Count - half))
                else
                    store block ordinals

                true

    /// Removes the ordinal; false when it was absent.
    member _.Remove(ordinal: int) =
        if count = 0 || ordinal < heads[0] || ordinal > last then
            false
        else
            let block = locate ordinal
            let ordinals = decode block
            let at = ordinals.BinarySearch ordinal

            if at < 0 then
                false
            else
                ordinals.RemoveAt at
                count <- count - 1

                if ordinals.Count = 0 then
                    removeBlock block
                else
                    store block ordinals

                if ordinal = last then
                    refreshLast ()

                true

    /// Drops spare block slots and spare bytes in each block.
    member _.TrimExcess() =
        let size = max 1 blockCount
        Array.Resize(&heads, size)
        Array.Resize(&counts, size)
        Array.Resize(&lengths, size)
        Array.Resize(&blocks, size)

        for block in 0 .. blockCount - 1 do
            if blocks[block].Length > lengths[block] then
                Array.Resize(&blocks[block], lengths[block])

    /// The bytes the posting holds, for sizing.
    member _.Bytes =
        let mutable total = 20L * int64 heads.Length

        for block in 0 .. blockCount - 1 do
            total <- total + int64 blocks[block].Length

        total

    member private _.Ordinals =
        seq {
            for block in 0 .. blockCount - 1 do
                yield! decode block
        }

    interface IReadOnlyCollection<int> with
        member _.Count = count
        member this.GetEnumerator() = this.Ordinals.GetEnumerator()

        member this.GetEnumerator() : Collections.IEnumerator =
            (this.Ordinals :> Collections.IEnumerable).GetEnumerator()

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
    let postings = Dictionary<UInt128, Posting>()
    let documents = List<byte array | null>()

    let tokenOf (piece: string) =
        use tokens = keys.Tokens()
        tokens.Token(ReadOnlySpan<byte>(Encoding.UTF8.GetBytes piece))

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
        use searchTokens = keys.Tokens()
        SearchPieces.tokens searchTokens texts

    let seal owner (texts: string array) : byte array | null =
        if Array.isEmpty texts then
            null
        else
            keys.Seal owner (encode texts)

    let add ordinal token =
        match postings.TryGetValue token with
        | true, posting -> posting.Add ordinal |> ignore
        | false, _ ->
            let posting = Posting()
            posting.Add ordinal |> ignore
            postings.Add(token, posting)

    let remove ordinal token =
        match postings.TryGetValue token with
        | true, posting ->
            posting.Remove ordinal |> ignore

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

        documents[ordinal] <- seal owner texts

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
                        && others |> List.forall (fun posting -> posting.Contains ordinal))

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
                                lists |> List.forall (fun posting -> posting.Contains ordinal)),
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

    /// Fills an empty index with one document per ordinal, in ordinal order. Tokens and seals are
    /// computed on up to `degree` threads, and each thread appends to the postings of its own
    /// tokens, so every posting is built in ordinal order and the result is the same at every
    /// degree. Documents are taken in chunks, so the tokens held at once stay bounded.
    member _.Load(texts: struct (Guid * string array) array, degree: int) =
        if documents.Count > 0 || postings.Count > 0 then
            invalidOp "Only an empty index is loaded."

        let options = ParallelOptions(MaxDegreeOfParallelism = degree)
        let shards = Array.init degree (fun _ -> Dictionary<UInt128, Posting>())
        let chunk = 1024

        for first in 0..chunk .. texts.Length - 1 do
            let count = min chunk (texts.Length - first)
            let chunkTokens = Array.zeroCreate<UInt128 array> count
            let chunkSealed = Array.zeroCreate<byte array | null> count

            Parallel.For(
                0,
                count,
                options,
                fun offset ->
                    let struct (owner, documentTexts) = texts[first + offset]
                    chunkTokens[offset] <- tokens documentTexts |> Array.ofSeq
                    chunkSealed[offset] <- seal owner documentTexts
            )
            |> ignore

            Parallel.For(
                0,
                degree,
                options,
                fun shard ->
                    let owned = shards[shard]

                    for offset in 0 .. count - 1 do
                        for token in chunkTokens[offset] do
                            if int (uint64 token % uint64 degree) = shard then
                                match owned.TryGetValue token with
                                | true, posting -> posting.Add(first + offset) |> ignore
                                | false, _ ->
                                    let posting = Posting()
                                    posting.Add(first + offset) |> ignore
                                    owned.Add(token, posting)
            )
            |> ignore

            documents.AddRange chunkSealed

        for shard in shards do
            for KeyValue(token, posting) in shard do
                postings.Add(token, posting)

    /// Drops the spare capacity a bulk build leaves in each posting; later changes grow only the
    /// postings they touch.
    member _.TrimExcess() =
        for posting in postings.Values do
            posting.TrimExcess()

        documents.TrimExcess()

    member _.Postings = postings :> IReadOnlyDictionary<UInt128, Posting>
    member _.Count = documents.Count
