module ClaimGrind.Tests.SessionActivityTests

open System
open Expecto
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire

let private ages =
    testCase
        "only one plain number of milliseconds says when the person last did something"
        (fun () ->
            for sent, milliseconds in
                [ [ "0" ], 0.; [ "4200" ], 4200.; [ "007" ], 7.; [ "86400000" ], 86_400_000. ] do
                Expect.equal
                    (SessionActivity.tryAge sent)
                    (Some(TimeSpan.FromMilliseconds milliseconds))
                    $"{sent}"

            for sent in
                [
                    []
                    [ "" ]
                    [ " 5" ]
                    [ "5 " ]
                    [ "-5" ]
                    [ "+5" ]
                    [ "5.0" ]
                    [ "5e3" ]
                    [ "0x5" ]
                    [ "1,000" ]
                    [ "5, 5" ]
                    [ "٥" ]
                    [ "now" ]
                    [ "86400001" ]
                    [ "99999999999999999999" ]
                    [ "5"; "5" ]
                    [ "5"; "" ]
                ] do
                Expect.isNone (SessionActivity.tryAge sent) $"{sent} says nothing")

let private ends =
    let instant = DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero)
    let minutes = TimeSpan.FromMinutes: float -> TimeSpan

    let from ago idle expiry =
        SessionEnd.from instant (instant - minutes ago) (minutes idle) (instant + minutes expiry)

    testCase "the earlier limit ends the session, and a page can tell which" (fun () ->
        for actual, limit, remaining, notice, wire in
            [
                from 10. 30. 400.,
                SessionLimit.Idle,
                20.,
                2.,
                "IDLE;remaining=1200000;notice=120000"
                from 10. 30. 5.,
                SessionLimit.SignIn,
                5.,
                2.,
                "SIGN_IN;remaining=300000;notice=120000"
                // At the same moment, staying would not help.
                from 10. 30. 20.,
                SessionLimit.SignIn,
                20.,
                2.,
                "SIGN_IN;remaining=1200000;notice=120000"
                from 0. 3. 400., SessionLimit.Idle, 3., 1., "IDLE;remaining=180000;notice=60000"
                from 40. 30. 400., SessionLimit.Idle, 0., 2., "IDLE;remaining=0;notice=120000"
            ] do
            Expect.equal
                actual
                {
                    Limit = limit
                    Remaining = minutes remaining
                    Notice = minutes notice
                }
                wire

            Expect.equal (SessionActivity.formatEnd actual) wire "As the page reads it")

[<Tests>]
let tests = testList "What a page says about the person" [ ages; ends ]
