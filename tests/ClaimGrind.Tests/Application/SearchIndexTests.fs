module ClaimGrind.Tests.SearchIndexTests

open System
open System.Security.Cryptography
open Expecto
open ClaimGrind.Application.ReadModel
open ClaimGrind.Application.Storage

let private tokenKey = Array.init 32 byte

/// Keys whose tokens use a fixed key and whose sealing is a copy: the index's structure, not its
/// cryptography, is under test here.
let private keys =
    {
        Tokens = fun () -> new SearchTokens(tokenKey)
        Seal = fun _ plain -> Array.copy plain
        Open = fun _ envelope -> Array.copy envelope
    }

let private owner = Guid.Parse "0c0c0c0c-0000-4000-8000-000000000001"

let private search (index: SearchIndex) query =
    index
        .Confirm(
            query,
            index.Candidates(query, fun _ -> true),
            (fun _ -> owner),
            Int32.MaxValue,
            Int32.MaxValue
        )
        .Matches

[<Tests>]
let tests =
    testList
        "resident search index"
        [
            testCase "a reused token state gives the one-shot HMAC-SHA256 of every piece"
            <| fun () ->
                let oneShot (piece: byte array) =
                    Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(
                        ReadOnlySpan<byte>(HMACSHA256.HashData(tokenKey, piece), 0, 16)
                    )

                // Empty, one byte, the longest three-scalar piece (12 bytes), and SHA-256 block edges.
                let vectors =
                    [ 0; 1; 3; 12; 55; 56; 63; 64; 65; 128 ]
                    |> List.map (fun length ->
                        Array.init length (fun index -> byte (index * 7 + length)))

                use tokens = new SearchTokens(tokenKey)

                // Twice through, so each token follows a reset.
                for vector in vectors @ vectors do
                    Expect.equal
                        (tokens.Token(ReadOnlySpan<byte> vector))
                        (oneShot vector)
                        $"The token of {vector.Length} bytes"

            testCase "pieces hashed from one encoding give the tokens of the pieces as strings"
            <| fun () ->
                let texts =
                    [|
                        ""
                        "a"
                        "ab"
                        "abcab"
                        "ströms"
                        "e\u0301e\u0301"
                        "x\U0001F600y\U0001F600"
                        "lone\uD800surrogate"
                        "日本語のテキスト"
                    |]
                    |> Array.map (fun text -> Text.RegularExpressions.Regex.Unescape text)

                use tokens = new SearchTokens(tokenKey)

                let expected =
                    texts
                    |> Seq.collect SearchPieces.ofText
                    |> Seq.distinct
                    |> Seq.map (fun piece ->
                        tokens.Token(
                            ReadOnlySpan<byte>(Text.Encoding.UTF8.GetBytes(piece: string))
                        ))
                    |> Set.ofSeq

                for text in texts do
                    Expect.equal
                        (SearchPieces.tokens tokens [| text |] |> Set.ofArray)
                        (texts
                         |> Seq.filter ((=) text)
                         |> Seq.collect SearchPieces.ofText
                         |> Seq.map (fun piece ->
                             tokens.Token(
                                 ReadOnlySpan<byte>(Text.Encoding.UTF8.GetBytes(piece: string))
                             ))
                         |> Set.ofSeq)
                        $"The tokens of {text}"

                Expect.equal
                    (SearchPieces.tokens tokens texts |> Set.ofArray)
                    expected
                    "The tokens of all texts"

            testCase "pieces count Unicode scalars, not UTF-16 code units"
            <| fun () ->
                let pieces = SearchPieces.ofText "a🚗b" |> Set.ofSeq
                Expect.containsAll pieces [ "🚗"; "a🚗"; "🚗b"; "a🚗b" ] "Scalar pieces"

                let strict = Text.UTF8Encoding(false, true)

                for piece in pieces do
                    Expect.equal
                        (strict.GetBytes piece |> strict.GetString)
                        piece
                        "Every piece is whole scalars"

                Expect.isTrue (snd (SearchPieces.ofQuery "🚗🚗🚗")) "Three scalars are one exact piece"
                Expect.isFalse (snd (SearchPieces.ofQuery "🚗🚗🚗🚗")) "Four scalars are confirmed"

            testCase "a document set again loses its old pieces"
            <| fun () ->
                let index = SearchIndex keys
                index.Set(0, owner, [| "abc" |])
                index.Set(0, owner, [| "xyz" |])
                Expect.isEmpty (search index "abc") "The old text no longer matches"
                Expect.equal (search index "xyz") [ 0 ] "The new text matches"
                index.Set(0, owner, [||])
                Expect.isEmpty (search index "xyz") "A removed document matches nothing"
                Expect.equal index.Postings.Count 0 "No posting is left"

            testCase "an empty query matches every document with text, as LIKE '%%' does"
            <| fun () ->
                let index = SearchIndex keys
                index.Set(0, owner, [| "a" |])
                index.Set(2, owner, [| "b" |])
                Expect.equal (search index "") [ 0; 2 ] "Documents with text"

            testCase "a request confirms no more texts than its budget and resumes after the last"
            <| fun () ->
                let index = SearchIndex keys

                for ordinal in 0..5 do
                    index.Set(ordinal, owner, [| (if ordinal = 4 then "aaaa" else "aaa baaa") |])

                let rec follow start pages =
                    let page =
                        index.Confirm(
                            "aaaa",
                            Seq.init (6 - start) ((+) start),
                            (fun _ -> owner),
                            10,
                            2
                        )

                    let pages = page :: pages

                    match page.More, page.LastExamined with
                    | true, ValueSome last -> follow (last + 1) pages
                    | _ -> List.rev pages

                let pages = follow 0 []

                Expect.equal
                    (pages |> List.collect _.Matches)
                    [ 4 ]
                    "Following the pages finds the match"

                Expect.equal
                    (pages |> List.map _.Matches)
                    [ []; []; [ 4 ] ]
                    "Each request examines two candidates; the first two find none"

                Expect.isFalse (List.last pages).More "The last page says nothing remains"

                let exact = index.Confirm("aaa", Seq.init 6 id, (fun _ -> owner), 2, 0)
                Expect.equal exact.Matches [ 0; 1 ] "An exact query needs no budget"
                Expect.isTrue exact.More "More exact matches remain"

            testCase
                "a compact posting holds the same ordinals as a sorted set under random changes"
            <| fun () ->
                let random = Random 20261223
                let posting = Posting()
                let expected = Collections.Generic.SortedSet<int>()

                for step in 1..20000 do
                    // Mostly small gaps, sometimes gaps that need several varint bytes.
                    let ordinal =
                        if step % 50 = 0 then
                            random.Next(0, Int32.MaxValue)
                        else
                            random.Next(0, 3000)

                    if random.Next 3 = 0 then
                        Expect.equal
                            (posting.Remove ordinal)
                            (expected.Remove ordinal)
                            $"Remove {ordinal}"
                    else
                        Expect.equal (posting.Add ordinal) (expected.Add ordinal) $"Add {ordinal}"

                    if step % 997 = 0 then
                        Expect.sequenceEqual
                            (List.ofSeq posting)
                            (List.ofSeq expected)
                            $"Ordinals at step {step}"

                Expect.equal posting.Count expected.Count "Count"
                Expect.sequenceEqual (List.ofSeq posting) (List.ofSeq expected) "Final ordinals"

                for probe in -1 :: [ 0..3100 ] @ [ Int32.MaxValue - 1 ] do
                    Expect.equal
                        (posting.Contains probe)
                        (expected.Contains probe)
                        $"Contains {probe}"

                for ordinal in List.ofSeq expected do
                    posting.Remove ordinal |> ignore

                Expect.equal posting.Count 0 "Emptied"
                Expect.isEmpty (List.ofSeq posting) "No ordinal is left"
                Expect.isFalse (posting.Contains 0) "An empty posting holds nothing"

            testCase "a loaded index equals one set document by document, at every degree"
            <| fun () ->
                // More documents than one load chunk, some without text, so chunk edges and gaps count.
                let random = Random 7
                let alphabet = "abcdeö "

                let texts =
                    Array.init 2500 (fun ordinal ->
                        let owner = Guid(ordinal, 0s, 0s, Array.zeroCreate 8)

                        let documentTexts =
                            if ordinal % 7 = 0 then
                                Array.empty
                            else
                                Array.init (1 + ordinal % 2) (fun _ ->
                                    String(
                                        Array.init (random.Next(1, 12)) (fun _ ->
                                            alphabet[random.Next alphabet.Length])
                                    ))

                        struct (owner, documentTexts))

                let expected = SearchIndex keys

                for ordinal, struct (owner, documentTexts) in Array.indexed texts do
                    expected.Set(ordinal, owner, documentTexts)

                let postingsOf (index: SearchIndex) =
                    index.Postings
                    |> Seq.map (fun entry -> entry.Key, List.ofSeq entry.Value)
                    |> Seq.sortBy fst
                    |> List.ofSeq

                for degree in [ 1; 3 ] do
                    let loaded = SearchIndex keys
                    loaded.Load(texts, degree)
                    Expect.equal loaded.Count expected.Count $"Documents at degree {degree}"

                    Expect.equal
                        (postingsOf loaded)
                        (postingsOf expected)
                        $"Postings at degree {degree}"

                    for ordinal, struct (owner, _) in Array.indexed texts do
                        Expect.equal
                            (loaded.Texts(ordinal, owner))
                            (expected.Texts(ordinal, owner))
                            $"Texts of {ordinal} at degree {degree}"

            testCase "a compact posting appends after its last ordinal once that is removed"
            <| fun () ->
                let posting = Posting()

                for ordinal in 1..10 do
                    posting.Add ordinal |> ignore

                posting.Remove 10 |> ignore
                posting.Add 12 |> ignore

                Expect.sequenceEqual
                    (List.ofSeq posting)
                    ([ 1..9 ] @ [ 12 ])
                    "The gap counts from 9"

                Expect.isFalse (posting.Contains 10) "The removed ordinal is gone"

            testCase "a compact posting takes about a byte per close ordinal"
            <| fun () ->
                let posting = Posting()

                for ordinal in 0..99999 do
                    posting.Add(ordinal * 3) |> ignore

                posting.TrimExcess()

                Expect.isLessThan
                    posting.Bytes
                    110000L
                    "Gaps of three take one byte each, heads aside"

            testCase "a query longer than three scalars is confirmed on the text"
            <| fun () ->
                let index = SearchIndex keys
                index.Set(0, owner, [| "abc bcd" |])
                index.Set(1, owner, [| "xabcdx" |])

                Expect.equal
                    (index.Candidates("abcd", fun _ -> true) |> List.ofSeq)
                    [ 0; 1 ]
                    "Both hold every three-scalar piece"

                Expect.equal (search index "abcd") [ 1 ] "Only one holds the query"
        ]
