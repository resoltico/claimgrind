module ClaimGrind.IntegrationTests.ContainerPortTests

open System
open System.Net
open System.Net.Sockets
open Docker.DotNet.Models
open DotNet.Testcontainers.Builders
open Expecto
open ClaimGrind.TestSupport

let private idle (publish: CreateContainerParameters -> unit) =
    ContainerBuilder(PostgresBaseline.image ())
        .WithLabel("claimgrind.test", "container-port")
        .WithLabel("claimgrind.test-run", Guid.NewGuid().ToString("D"))
        .WithEntrypoint("sleep")
        .WithCommand("30")
        .WithPortBinding(5432, true)
        .WithCreateParameterModifier(publish)
        .Build()

[<Tests>]
let tests =
    testList
        "container ports"
        [
            testCaseTask "a container starts on a port outside the host's own ranges" (fun () ->
                task {
                    let container = idle FixturePorts.publish

                    try
                        do! container.StartAsync()
                        let port = int (container.GetMappedPublicPort 5432)
                        Expect.isLessThan port 32768 "The reserved range"

                        Expect.throwsT<SocketException>
                            (fun () ->
                                use listener = new TcpListener(IPAddress.Loopback, port)
                                listener.ExclusiveAddressUse <- true
                                listener.Start())
                            "The container holds 127.0.0.1 itself"
                    finally
                        container.DisposeAsync().AsTask().GetAwaiter().GetResult()
                })
            testCaseTask
                "a container does not start beside a program that holds its port"
                (fun () ->
                    task {
                        use reserved = FixturePorts.port ()
                        use listener = new TcpListener(IPAddress.Loopback, reserved.Number)
                        listener.ExclusiveAddressUse <- true
                        listener.Start()
                        let container = idle (FixturePorts.publishOn (fun () -> reserved.Number))

                        try
                            let! outcome =
                                task {
                                    try
                                        do! container.StartAsync()
                                        return None
                                    with error ->
                                        return Some error
                                }

                            match outcome with
                            | Some error ->
                                Expect.stringContains
                                    (string error)
                                    "address already in use"
                                    "The reason"
                            | None ->
                                failtest "The other program would have answered for the container."
                        finally
                            container.DisposeAsync().AsTask().GetAwaiter().GetResult()
                    })
        ]
