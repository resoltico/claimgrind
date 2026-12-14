namespace ClaimGrind.Application.Reads

open System
open System.Threading
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.RecordFormat
open Npgsql

module internal RegisterReads =
    let expiredBefore (tx: ReadTx) () =
        let connection = tx.Connection
        let token = tx.CancellationToken
        ExpiryFrontierStorage.read connection token

    let maintenance (tx: ReadTx) () =
        let connection = tx.Connection
        let token = tx.CancellationToken
        RegisterMaintenanceStore.read connection token
