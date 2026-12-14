module ClaimGrind.Tests.DecoderCorpora

open System
open System.Text
open Hedgehog
open Hedgehog.FSharp

/// Hostile input corpora for the boundaries that turn externally supplied bytes into typed values.
/// Sizes stay well inside each boundary's own limit so the property exercises decoding rather than
/// the size guard, and so a shrunk counterexample stays small enough to read.
let private maximumBytes = 4096

let arbitraryBytes =
    Gen.array (Range.linear 0 maximumBytes) (Gen.byte (Range.constantBounded ()))

/// Every edit changes the original bytes. Include both insertion boundaries and the empty prefix.
let mutated (valid: byte array) =
    let insert =
        gen {
            let! offset = Gen.int32 (Range.constant 0 valid.Length)
            let! value = Gen.byte (Range.constantBounded ())
            return Array.insertAt offset value valid
        }

    if valid.Length = 0 then
        insert
    else
        let position = Gen.int32 (Range.constant 0 (valid.Length - 1))

        Gen.choice
            [
                gen {
                    let! offset = position
                    let! value = Gen.byte (Range.constant 0uy 254uy)
                    let replacement = if value < valid[offset] then value else value + 1uy
                    return Array.updateAt offset replacement valid
                }
                Gen.map (fun offset -> Array.removeAt offset valid) position
                insert
                Gen.map (fun length -> Array.take length valid) position
            ]

let private utf8 = UTF8Encoding(false, false)

/// JSON-shaped text that is legal to produce but hostile to consume: maximum nesting, oversized
/// numbers, duplicate names, lone surrogates, control characters, and byte-order marks.
let adversarialJson =
    let nested depth =
        String.replicate depth "[" + "0" + String.replicate depth "]"

    [
        nested 63
        nested 64
        nested 200
        "{\"a\":1,\"a\":2}"
        "{\"a\":" + String.replicate 400 "9" + "}"
        "{\"a\":\"" + String.replicate 2000 "\\u0000" + "\"}"
        "{\"a\":\"\\ud800\"}"
        "{\"a\":\"\\udfff\\ud800\"}"
        "﻿{\"a\":1}"
        "{\"a\":1}{\"a\":2}"
        "{\"a\":1} trailing"
        "{\"a\":1,}"
        "// comment\n{\"a\":1}"
        "{\"\":1}"
        String.replicate 500 "{\"a\":" + "1" + String.replicate 500 "}"
    ]
    |> List.map utf8.GetBytes
    |> Gen.item
    |> Gen.map Array.copy

/// Byte sequences that are not valid UTF-8, including truncated and overlong encodings.
let invalidUtf8 =
    let shapes =
        [
            [| 0xC3uy |]
            [| 0xE2uy; 0x82uy |]
            [| 0xF0uy; 0x9Fuy; 0x92uy |]
            [| 0xC0uy; 0x80uy |]
            [| 0xEDuy; 0xA0uy; 0x80uy |]
            [| 0xFFuy; 0xFEuy |]
            [| 0x7Buy; 0x22uy; 0x61uy; 0x22uy; 0x3Auy; 0x22uy; 0xFFuy; 0x22uy; 0x7Duy |]
        ]

    Gen.item shapes |> Gen.map Array.copy

let jsonLike = Gen.choice [ arbitraryBytes; adversarialJson; invalidUtf8 ]
