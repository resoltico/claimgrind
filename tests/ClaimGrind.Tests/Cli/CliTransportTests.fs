module ClaimGrind.Tests.CliTransportTests

open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.Domain
open ClaimGrind.Json


open System
open System.IO
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open ClaimGrind.Cli
open CliTransportFixture
open ClaimGrind.Tests.TransportFailureScenarios
open ClaimGrind.Tests.TransportBodyScenarios


[<Tests>]
let tests =
    testList
        "CLI service transport"
        [
            testCase "response bounds media status and cancellation guards reject" (fun () ->
                responseBounds ()
                dispatchGuards ()
                mediaVariants ()
                mixedMediaRefusals ()
                absentJsonMedia ()
                mixedCaseJsonMedia ())
            testCase
                "malformed business strings reach typed server rejection unchanged"
                malformedBusinessInput
            testCase "CLI retries a pre-dispatch rate limit once" retryRateLimit
            testCase
                "CLI leaves a rate limit standing when the host advises more than five seconds"
                standLongRateLimit
            testCase
                "CLI leaves a rate limit standing when the host's advised delay is unreadable"
                standUnreadableRateLimit
            testCase "CLI sends an unwitnessed change once more" resendUnwitnessed
            testCase
                "HTTP bodies near the byte cap cannot create oversized reply frames"
                frameResponseBounds
            testCase "valid HTTP replies at the byte cap fit CLI framing" frameResponseAtMaximum
            testCase "all result tags select the specified exit" resultExits
            testCase "catalogue methods handshake and exact input bytes are sent" requestBytes
            testCase "all typed service failure phases preserve mutation knowledge" failurePhases
            testCase
                "preparation preserves structured failures and refuses malformed contexts"
                preparationFailures
            testCase "invalid replies and forged status never settle a mutation" invalidReplies
            testCase
                "local cancellation unsupported invocation and pre-dispatch failure exits"
                localExits
        ]
