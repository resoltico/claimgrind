// A realm that an operator added: the import must neither replace it nor give it our theme.
import { writeFileSync } from "node:fs";
import path from "node:path";
import { expect } from "@playwright/test";
import { command, configuration, owned, shellImage } from "./owned-deployment.mjs";
import { passkeyContext } from "./virtual-passkey.mjs";

const otherRealmFile = "another-realm.json";
export const otherRealmName = "Another Realm";
export const writeOtherRealm = (origin, displayName) => {
  writeFileSync(
    path.join(owned, otherRealmFile),
    JSON.stringify({
      realm: "another-realm",
      displayName,
      enabled: true,
      sslRequired: "all",
      clients: [
        {
          clientId: "other-web",
          enabled: true,
          publicClient: true,
          standardFlowEnabled: true,
          redirectUris: [`${origin}/signin-oidc`],
        },
      ],
    }),
  );
  const mount = owned.replaceAll('"', '""');
  // configure-local assigns the import directory to the container UID.
  command(
    "docker",
    [
      "run",
      "--rm",
      "--network",
      "none",
      "--user",
      "0",
      "--mount",
      `type=bind,"source=${mount}",target=/work`,
      "--entrypoint",
      "/bin/sh",
      shellImage,
      "-ec",
      'install -m 0644 "/work/$1" "/work/$2/identity-import/$1"',
      "write-other-realm",
      otherRealmFile,
      path.basename(configuration),
    ],
    60_000,
  );
};
// The import deletes each realm file it handled, so no client secret stays on disk.
export const expectImportConsumed = () => {
  const mount = owned.replaceAll('"', '""');
  command(
    "docker",
    [
      "run",
      "--rm",
      "--network",
      "none",
      "--user",
      "0",
      "--mount",
      `type=bind,"source=${mount}",target=/work,readonly`,
      "--entrypoint",
      "/bin/sh",
      shellImage,
      "-ec",
      'test -d "/work/$1/identity-import" && test -z "$(ls -A "/work/$1/identity-import")"',
      "expect-import-consumed",
      path.basename(configuration),
    ],
    60_000,
  );
};
export const verifyOtherRealm = async (browser, origin, provider) => {
  const context = await passkeyContext(browser, { ignoreHTTPSErrors: true });
  try {
    const login = new URL("/realms/another-realm/protocol/openid-connect/auth", provider);
    login.search = new URLSearchParams({
      client_id: "other-web",
      redirect_uri: `${origin}/signin-oidc`,
      response_type: "code",
      scope: "openid",
    }).toString();
    const page = await context.newPage();
    const response = await page.goto(login.href);
    expect(response?.status()).toBe(200);
    await expect(page.locator("#kc-header-wrapper")).toHaveText(otherRealmName);
    await expect(page.locator("#username")).toBeVisible();
    await expect(page.locator('link[href$="/css/claimgrind.css"]')).toHaveCount(0);
  } finally {
    await context.close();
  }
};
