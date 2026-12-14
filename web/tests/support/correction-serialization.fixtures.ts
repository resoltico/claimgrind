// Independent literal two-group patch oracles; never derived from product metadata or encoding.
export const correctionSerializations = [
  [
    "KEEP",
    "KEEP",
    '{"operationId":"00000000-0000-4000-8000-000000000001","task":"case.correct","binding":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":"CC-3PBY-1JRP-Z70W-2VXH-71"},"expectedRevision":4},"inputs":{}}',
  ],
  [
    "KEEP",
    "UPDATE",
    '{"operationId":"00000000-0000-4000-8000-000000000001","task":"case.correct","binding":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":"CC-3PBY-1JRP-Z70W-2VXH-71"},"expectedRevision":4},"inputs":{"field:paymentDecisionDate":"2026-09-03","field:payableAmount":"2.0000","field:payableCurrency":"EUR"}}',
  ],
  [
    "KEEP",
    "CLEAR",
    '{"operationId":"00000000-0000-4000-8000-000000000001","task":"case.correct","binding":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":"CC-3PBY-1JRP-Z70W-2VXH-71"},"expectedRevision":4},"inputs":{"group:decision":"CLEAR"}}',
  ],
  [
    "UPDATE",
    "KEEP",
    '{"operationId":"00000000-0000-4000-8000-000000000001","task":"case.correct","binding":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":"CC-3PBY-1JRP-Z70W-2VXH-71"},"expectedRevision":4},"inputs":{"field:policyNumber":"Synthetic replacement","field:claimedAmount":"1.0000","field:claimedCurrency":"EUR"}}',
  ],
  [
    "UPDATE",
    "UPDATE",
    '{"operationId":"00000000-0000-4000-8000-000000000001","task":"case.correct","binding":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":"CC-3PBY-1JRP-Z70W-2VXH-71"},"expectedRevision":4},"inputs":{"field:policyNumber":"Synthetic replacement","field:claimedAmount":"1.0000","field:claimedCurrency":"EUR","field:paymentDecisionDate":"2026-09-03","field:payableAmount":"2.0000","field:payableCurrency":"EUR"}}',
  ],
  [
    "UPDATE",
    "CLEAR",
    '{"operationId":"00000000-0000-4000-8000-000000000001","task":"case.correct","binding":{"kind":"CASE","target":{"kind":"REFERENCE","caseReference":"CC-3PBY-1JRP-Z70W-2VXH-71"},"expectedRevision":4},"inputs":{"field:policyNumber":"Synthetic replacement","field:claimedAmount":"1.0000","field:claimedCurrency":"EUR","group:decision":"CLEAR"}}',
  ],
] as const;
