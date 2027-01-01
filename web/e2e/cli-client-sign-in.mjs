// A sign-in through the realm's CLI client: PKCE, a loopback receiver and the code exchange.
import { createHash, randomBytes } from "node:crypto";
import http from "node:http";
import { expect } from "@playwright/test";
import { passkeyContext } from "./virtual-passkey.mjs";

/** `signIn(page, arrived)` signs in on the themed page; `arrived` tells the address that ends it. */
export const verifyCliSignIn = async (browser, provider, signIn) => {
  const context = await passkeyContext(browser, { ignoreHTTPSErrors: true, locale: "en-US" });
  const state = randomBytes(24).toString("base64url");
  const verifier = randomBytes(32).toString("base64url");
  const challenge = createHash("sha256").update(verifier).digest("base64url");
  let authorize;
  const callback = new Promise((resolveCode) => {
    authorize = resolveCode;
  });
  const listener = http.createServer((request, response) => {
    const url = new URL(request.url ?? "/", "http://127.0.0.1");
    const code = url.searchParams.get("code");
    if (url.pathname === "/" && url.searchParams.get("state") === state && code !== null) {
      authorize(code);
      response.writeHead(200, { "Cache-Control": "no-store" });
      response.end("Synthetic sign-in complete");
    } else {
      response.writeHead(400);
      response.end("Unexpected callback");
    }
  });
  await new Promise((resolveListener) => {
    listener.listen(0, "127.0.0.1", resolveListener);
  });
  const redirect = `http://127.0.0.1:${listener.address().port}`;
  try {
    const page = await context.newPage();
    const endpoint = new URL("/realms/claimgrind/protocol/openid-connect/auth", provider);
    endpoint.search = new URLSearchParams({
      client_id: "claimgrind-cli",
      redirect_uri: redirect,
      response_type: "code",
      scope: "openid",
      code_challenge: challenge,
      code_challenge_method: "S256",
      state,
      kc_locale: "en",
    }).toString();
    await page.goto(endpoint.href);
    await expect(page.locator("#kc-page-title")).toHaveText("Sign in to ClaimGrind");
    await expect(page.locator('link[href$="/css/claimgrind.css"]')).toHaveCount(1);
    await signIn(page, (url) => url.href.startsWith(`${redirect}/?`));
    if (!page.url().startsWith(`${redirect}/?`)) {
      throw new Error("The CLI client did not return to its own loopback receiver.");
    }
    const code = await callback;
    const tokens = await context.request.post(
      new URL("/realms/claimgrind/protocol/openid-connect/token", provider).href,
      {
        form: {
          grant_type: "authorization_code",
          client_id: "claimgrind-cli",
          code,
          redirect_uri: redirect,
          code_verifier: verifier,
        },
      },
    );
    if (tokens.status() !== 200 || typeof (await tokens.json()).id_token !== "string") {
      throw new Error("The CLI realm client refused its synthetic code exchange.");
    }
  } finally {
    await context.close();
    await new Promise((resolveClose) => {
      listener.close(resolveClose);
    });
  }
};
