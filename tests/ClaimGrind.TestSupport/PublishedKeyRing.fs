/// Reads a published writer's key ring the way the writer does: through the installation data key.
module ClaimGrind.TestSupport.PublishedKeyRing

open System
open System.IO
open System.Threading
open Microsoft.Extensions.DependencyInjection
open ClaimGrind.Application.Storage
open ClaimGrind.Server

/// Data Protection over `directory`, sealed by the installation the connection and data key open.
let services (connectionFile: string) (dataKeyFile: string) (directory: string) =
    let masterKey =
        MasterKeyFile.read dataKeyFile
        |> Option.defaultWith (fun () -> failwith "The published data key file is not readable.")

    use source = InstallationCheck.dataSource (File.ReadAllText connectionFile)

    let _, cipher =
        (InstallationCheck.openRuntime source masterKey CancellationToken.None)
            .GetAwaiter()
            .GetResult()

    let collection = ServiceCollection()

    SessionKeys.protection
        (DirectoryInfo directory)
        (KeyRingSeal(cipher.SealKeyRing, cipher.OpenKeyRing))
        collection

    collection.BuildServiceProvider()
