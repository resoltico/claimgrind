namespace ClaimGrind.Application.ReadModel

open System.Runtime.CompilerServices

/// A private value the resident read model keeps in process memory to select, order, count and
/// total cases. It has no printable form: `ToString`, string interpolation and F# structured
/// formatting all show a placeholder, so a record, log template or exception message that
/// captures one never carries the value. It is a struct with a private field, not a record,
/// because structured formatting prints a record's fields whatever its `ToString` says. A
/// serializer finds nothing to write: it has no property, only the `Reveal` method that code
/// calls explicitly, and a public type with a property would be serialized.
[<Struct; IsReadOnly>]
type internal Concealed<'T> =
    val private hidden: 'T
    new(value: 'T) = { hidden = value }
    member this.Reveal() = this.hidden
    override _.ToString() = "<concealed>"
