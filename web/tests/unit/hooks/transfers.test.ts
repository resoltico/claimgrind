import { expect, it, vi } from "vitest";
import { Transfers, transferFailed } from "../../../src/hooks/transfers";
import { localNotice } from "../../../src/protocol/notices";

const owner = {
  serviceOrigin: location.origin,
  installationId: "10000000-0000-4000-8000-000000000001",
  actorId: "10000000-0000-4000-8000-000000000002",
  sessionEpoch: 1,
};
const failure = localNotice("downloadFailed");
const place = { subject: "file", owner, visit: 1, failure };

it("never settles a transfer that ended, although its work goes on", async () => {
  const transfers = new Transfers();
  const work = Promise.withResolvers<undefined>();
  const save = vi.fn(() => ({ kind: "SAVED" }) as const);
  const first = transfers.start("name", place, async () => {
    await work.promise;
    return save;
  });
  transfers.stop("name", localNotice("cancelled"));
  const second = transfers.start("name", place, () => Promise.withResolvers<never>().promise);
  work.resolve(undefined);
  await expect(first).resolves.toBeNull();
  expect(save).not.toHaveBeenCalled();
  expect(transfers.view("name", owner).kind).toBe("RUNNING");
  transfers.end();
  void second;
});

it("runs one transfer under a name and says so if its work breaks", async () => {
  const transfers = new Transfers();
  const broken = transfers.start("name", place, () => Promise.reject(new Error("synthetic")));
  await expect(
    transfers.start("name", place, () => Promise.resolve(() => transferFailed(failure))),
  ).resolves.toBeNull();
  await broken;
  expect(transfers.view("name", owner)).toEqual(transferFailed(failure));
});

it("shows a transfer to its owner alone", () => {
  const transfers = new Transfers();
  void transfers.start("name", place, () => Promise.withResolvers<never>().promise);
  expect(transfers.view("name", owner).kind).toBe("RUNNING");
  expect(transfers.view("name", null).kind).toBe("IDLE");
  expect(transfers.view("name", { ...owner, sessionEpoch: 2 }).kind).toBe("IDLE");
  transfers.admitOwner("name", { ...owner, actorId: "10000000-0000-4000-8000-000000000003" });
  expect(transfers.view("name", owner).kind).toBe("IDLE");
});
