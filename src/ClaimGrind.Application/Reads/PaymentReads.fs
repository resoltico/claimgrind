namespace ClaimGrind.Application.Reads

open System
open System.Threading
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.RecordFormat
open Npgsql

module internal PaymentReads =
    let paymentPage (tx: ReadTx) (query: PaymentStorage.PageQuery) =
        let connection = tx.Connection
        let token = tx.CancellationToken
        PaymentStorage.page connection query token

    let latestPayments (tx: ReadTx) (parent, limit) =
        let connection = tx.Connection
        let token = tx.CancellationToken
        PaymentStorage.latest connection (parent, limit) token
