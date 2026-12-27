// What ClaimGrind says to a sign-in about itself: the state that the browser and the command line show.
import { request } from "@playwright/test";
import { consumerContractIdentity } from "../../contracts/client.ts";

const stateIn = async (answer) => {
  const reply = await answer.json();
  const state = reply.outcome?.data?.requester?.kind;
  if (state === undefined) {
    throw new Error(
      `ClaimGrind answered ${answer.status()} without a state: ${JSON.stringify(reply.hostFailure ?? null)}`,
    );
  }
  return state;
};

/** The state of a CLI access token, asked without any browser cookie. */
export const bearerState = async (origin, { access_token }) => {
  const context = await request.newContext({ ignoreHTTPSErrors: true });
  try {
    return await stateIn(
      await context.post(`${origin}/api/context`, {
        headers: {
          Authorization: `Bearer ${access_token}`,
          "ClaimGrind-Contract": consumerContractIdentity,
        },
        data: {},
      }),
    );
  } finally {
    await context.dispose();
  }
};

/** The state of the session that the browser context holds. */
export const browserState = async (context, origin) => {
  const headers = { "ClaimGrind-Contract": consumerContractIdentity };
  const session = await context.request.get(`${origin}/api/session`, { headers });
  const { antiforgeryToken } = (await session.json()).outcome.data;
  return stateIn(
    await context.request.post(`${origin}/api/context`, {
      headers: { ...headers, Origin: origin, "X-ClaimGrind-Antiforgery": antiforgeryToken },
      data: {},
    }),
  );
};
