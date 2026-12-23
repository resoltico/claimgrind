module ClaimGrind.Tests.SearchIndexTests

open System
open System.Security.Cryptography
open Expecto
open ClaimGrind.Application.ReadModel

/// Keys whose tokens are unkeyed and whose sealing is a copy: the index's structure, not its
/// cryptography, is under test here.
let private keys =
    {
        Token =
            fun piece ->
                Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(
                    ReadOnlySpan<byte>(SHA256.HashData piece, 0, 16)
                )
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
