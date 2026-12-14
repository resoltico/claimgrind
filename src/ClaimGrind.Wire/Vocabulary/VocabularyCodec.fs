namespace ClaimGrind.Wire

/// Wire vocabularies use the same typed adapter as canonical business inputs.
module VocabularyCodec =
    let select accepts values =
        ClaimGrind.RecordFormat.VocabularyCodec.select accepts values

    let create values =
        ClaimGrind.RecordFormat.VocabularyCodec.create values
