namespace ClaimGrind.Application.Reads

open System
open System.Threading
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.RecordFormat
open Npgsql

module internal ReminderReads =
    let findReminder (tx: ReadTx) id =
        let connection = tx.Connection
        let token = tx.CancellationToken
        WorkStorage.findReminder connection id token

    let reminderPage (tx: ReadTx) (query: WorkStorage.PageQuery) =
        let connection = tx.Connection
        let token = tx.CancellationToken
        WorkStorage.page connection query token
