// Which event settings the realm update changes, for each state an operator can have left. The new
// realm's own settings and the live update are checked by compose-restart-smoke.sh.
import assert from "node:assert/strict";
import { test } from "node:test";
import {
  eventRetentionSeconds,
  importedRealm,
  missingEventSettings,
  recordedEvents,
} from "../deployment/identity-realm.mjs";

const none = { "sign-in": false, operator: false };
const kept = /^The realm keeps its (sign-in|operator) events for ever\./u;
const flood = /^The realm records failed sign-ins/u;

// As Keycloak answers for a realm that never recorded anything.
const silent = {
  eventsEnabled: false,
  eventsExpiration: undefined,
  enabledEventTypes: [],
  adminEventsEnabled: false,
  adminEventsDetailsEnabled: false,
  attributes: { realmReusableOtpCode: "false", operatorNote: "keep me" },
};
const settled = {
  eventsEnabled: true,
  eventsExpiration: eventRetentionSeconds,
  enabledEventTypes: recordedEvents,
  adminEventsEnabled: true,
  adminEventsDetailsEnabled: false,
  attributes: { ...silent.attributes, adminEventsExpiration: String(eventRetentionSeconds) },
};

const settle = (realm, stored = none) => {
  const { change, warnings } = missingEventSettings(realm, stored);
  const after = { ...realm, ...change };
  // A second run finds nothing left to change, and says the same again.
  assert.deepEqual(missingEventSettings(after, stored), { change: {}, warnings });
  return { change, warnings, after };
};

test("a silent realm records everything declared and keeps every other attribute", () => {
  const { after, warnings } = settle(silent);
  assert.deepEqual(after, settled);
  assert.deepEqual(warnings, []);
});

test("a new realm needs no change", () => {
  const realm = importedRealm({
    webOrigin: "https://claimgrind.test",
    signInCallback: "https://claimgrind.test/signin-oidc",
    webSecret: "synthetic",
    serviceSecret: "synthetic",
    ownerSubject: "synthetic",
    ownerPassword: "synthetic",
  });
  assert.deepEqual(missingEventSettings(realm, none), { change: {}, warnings: [] });
});

test("an operator's own event types and shorter or longer expiry stay", () => {
  for (const seconds of [86_400, 400 * 86_400]) {
    const { change, warnings } = settle({
      ...settled,
      eventsExpiration: seconds,
      enabledEventTypes: ["REGISTER", "LOGIN"],
      attributes: { ...silent.attributes, adminEventsExpiration: String(seconds) },
    });
    assert.deepEqual(Object.keys(change), ["enabledEventTypes"]);
    assert.deepEqual(new Set(change.enabledEventTypes), new Set(["REGISTER", ...recordedEvents]));
    assert.deepEqual(warnings, []);
  }
});

test("a realm that records every type, or failed sign-ins, stays so with a warning", () => {
  for (const enabledEventTypes of [[], [...recordedEvents, "LOGIN_ERROR"]]) {
    const { change, warnings } = settle({ ...settled, enabledEventTypes });
    assert.deepEqual(change, {});
    assert.equal(warnings.length, 1);
    assert.match(warnings[0], flood);
  }
});

test("no expiry is set where it would delete an operator's events", () => {
  const recording = { ...silent, eventsEnabled: true, adminEventsEnabled: true };
  const listed = { ...recording, enabledEventTypes: ["LOGIN"] };
  for (const [realm, stored] of [
    [listed, none],
    [silent, { "sign-in": true, operator: true }],
  ]) {
    const { after, warnings } = settle(realm, stored);
    assert.equal(after.eventsExpiration, undefined);
    assert.deepEqual(after.attributes, silent.attributes);
    assert.equal(after.eventsEnabled && after.adminEventsEnabled, true);
    assert.deepEqual(new Set(after.enabledEventTypes), new Set(recordedEvents));
    assert.deepEqual(
      warnings.map((text) => kept.exec(text)?.[1]),
      ["sign-in", "operator"],
    );
  }
});

test("the two kinds of event are settled apart", () => {
  const { after, warnings } = settle(silent, { "sign-in": false, operator: true });
  assert.equal(after.eventsExpiration, eventRetentionSeconds);
  assert.equal(after.attributes.adminEventsExpiration, undefined);
  assert.deepEqual(
    warnings.map((text) => kept.exec(text)?.[1]),
    ["operator"],
  );
});
