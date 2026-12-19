module ClaimGrind.ServerTests.PrivilegedProcessTests

open System.Text
open ClaimGrind.Server
open Expecto

[<Tests>]
let tests =
    testCase "a privileged server process refuses to start"
    <| fun () ->
        let refused =
            try
                HostProgram.refusePrivileged true
                false
            with WebStartupException WebStartupProblem.PrivilegedProcess ->
                true

        Expect.isTrue refused "Root is refused"
        HostProgram.refusePrivileged false

        Expect.stringContains
            (Encoding.UTF8.GetString(
                WebStartupDiagnostics.encode [ WebStartupProblem.PrivilegedProcess ]
            ))
            "\"code\":\"PRIVILEGED_PROCESS\""
            "The refusal carries its code"
