import http from "node:http";
import { createHash, randomBytes, randomInt } from "node:crypto";
import { spawnSync } from "node:child_process";
import { existsSync, readFileSync, writeFileSync } from "node:fs";
import https from "node:https";
import net from "node:net";
import path from "node:path";
import process from "node:process";
import { chromium, expect } from "@playwright/test";
import { enrolOwner, signInOwner } from "./identity-sign-in.mjs";
import { passkeyContext } from "./virtual-passkey.mjs";

const [root, owned] = process.argv.slice(2);
const { consumerContractIdentity, presentationLanguages, presentationPseudolanguage } =
  await import(path.join(root, "contracts/client.ts"));
const { operationId } = await import(path.join(root, "web/src/operation/operationId.ts"));
const businessZone = "Europe/Riga";
const configuration = path.join(owned, "configuration $CLAIMGRIND_QA_PATH # :, \" \\' end\\");
const composeFile = path.join(root, "deployment/compose.yaml");
const cleanupImage = JSON.parse(
  readFileSync(path.join(root, "db/postgresql-baseline.json"), "utf8"),
).supportedMajors[0].containerImage;
let project;
let stage = "configure";
let sequence = 0;
const progress = (value) => {
  stage = value;
  writeFileSync(path.join(owned, "deployment.progress"), `${stage}\n`, { mode: 0o600 });
};
/** Notes which lines of these scripts failed. An error's own text can hold private data; they cannot. */
const recordPlace = (error) => {
  const frames = String(error?.stack).matchAll(/\/web\/e2e\/([a-z-]+\.mjs:\d+):\d+/gu);
  const place = [...frames].slice(0, 6).map(([, frame]) => frame);
  writeFileSync(path.join(owned, "deployment.place"), `${place.join(" ")}\n`, { mode: 0o600 });
};
const command = (executable, args, timeout = 1_200_000, expectedExit = 0) => {
  // Compose interpolation must never select an operator's existing configuration or project.
  const environment = Object.fromEntries(
    Object.entries(process.env).filter(
      ([name]) => !name.startsWith("CLAIMGRIND_") && !name.startsWith("COMPOSE_"),
    ),
  );
  const result = spawnSync(executable, args, {
    cwd: root,
    env: environment,
    timeout,
    maxBuffer: 8_388_608,
    encoding: "utf8",
    stdio: "pipe",
  });
  const prefix = process.argv[4] === "cleanup" ? "cleanup-command" : "command";
  const output = [result.stdout ?? "", result.stderr ?? ""].join("\n");
  writeFileSync(path.join(owned, `${prefix}-${sequence++}.log`), output, { mode: 0o600 });
  if (result.error !== undefined || result.status !== expectedExit) {
    throw new Error("Owned deployment command refused.", { cause: result.error });
  }
  return result.stdout;
};
const compose = (...args) => {
  if (!/^claimgrind-[a-f0-9]{16}$/u.test(project ?? "")) {
    throw new Error("Invalid owned project identity.");
  }
  return command("docker", [
    "compose",
    "--project-name",
    project,
    "--env-file",
    path.join(configuration, "compose.env"),
    "--file",
    composeFile,
    ...args,
  ]);
};
const rejectUnstartedIdentity = () => {
  const configurationValue = JSON.parse(compose("config", "--format", "json"));
  const { identity } = configurationValue.services;
  const probe = identity.healthcheck.test;
  if (probe[0] !== "CMD") {
    throw new Error("The owned identity readiness probe must be an explicit command.");
  }
  command(
    "docker",
    [
      "run",
      "--rm",
      "--name",
      `${project}-readiness-negative`,
      "--label",
      `claimgrind.configuration=${project}`,
      "--network",
      "none",
      "--entrypoint",
      probe[1],
      identity.image,
      ...probe.slice(2),
    ],
    120_000,
    1,
  );
};
const qualifyIdentityMemory = () => {
  const identity = compose("ps", "--quiet", "identity").trim();
  if (!/^[a-f0-9]{64}$/u.test(identity)) {
    throw new Error("The owned identity container was not uniquely selected.");
  }
  const memory = command(
    "docker",
    ["inspect", "--format", "{{.HostConfig.Memory}}", identity],
    60_000,
  ).trim();
  if (memory !== "2147483648") {
    throw new Error("The owned identity container does not retain its memory bound.");
  }
};
// The restart frees the port for a moment. The system and Docker give out higher ones to others, who
// could take it then.
const port = async (attempts = 20) => {
  const candidate = randomInt(20_000, 30_000);
  const free = await new Promise((resolve, reject) => {
    const server = net.createServer();
    server.on("error", (error) => (error.code === "EADDRINUSE" ? resolve(false) : reject(error)));
    server.listen(candidate, "127.0.0.1", () => {
      server.close((error) => (error ? reject(error) : resolve(true)));
    });
  });
  if (free) {
    return candidate;
  }
  if (attempts === 1) {
    throw new Error("No free port was found for the deployment.");
  }
  return port(attempts - 1);
};
const settings = () =>
  Object.fromEntries(
    readFileSync(path.join(configuration, "compose.env"), "utf8")
      .trim()
      .split("\n")
      .map((line) => {
        const position = line.indexOf("=");
        return [line.slice(0, position), line.slice(position + 1)];
      }),
  );
const ready = (address, ca) =>
  new Promise((resolve) => {
    const request = https.get(
      address,
      {
        ca,
        timeout: 2_000,
        family: 4,
        lookup: (_hostname, _options, callback) => callback(null, "127.0.0.1", 4),
      },
      (response) => {
        response.resume();
        response.once("end", () => resolve(response.statusCode === 200));
      },
    );
    request.once("error", () => resolve(false));
    request.once("timeout", () => request.destroy());
  });
const awaitReady = async (origin, ca, route = "/health/ready") => {
  const deadline = Date.now() + 240_000;
  while (Date.now() < deadline) {
    if (await ready(`${origin}${route}`, ca)) {
      return;
    }
    await new Promise((resolve) => {
      setTimeout(resolve, 300);
    });
  }
  throw new Error("Owned deployment readiness deadline.");
};
// Dependency detail is answered only on the writer's private health socket.
const awaitIdentity = async () => {
  const deadline = Date.now() + 240_000;
  while (Date.now() < deadline) {
    try {
      compose("exec", "-T", "writer", "dotnet", "claimgrind-server.dll", "probe", "identity");
      return;
    } catch {
      await new Promise((resolve) => {
        setTimeout(resolve, 1000);
      });
    }
  }
  throw new Error("Owned deployment identity readiness deadline.");
};
// A realm that an operator added: the import must neither replace it nor give it our theme.
const otherRealmFile = "another-realm.json";
const otherRealmName = "Another Realm";
const writeOtherRealm = (origin, displayName) => {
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
      cleanupImage,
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
const expectImportConsumed = () => {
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
      cleanupImage,
      "-ec",
      'test -d "/work/$1/identity-import" && test -z "$(ls -A "/work/$1/identity-import")"',
      "expect-import-consumed",
      path.basename(configuration),
    ],
    60_000,
  );
};
const verifyOtherRealm = async (browser, origin, provider) => {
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
const payload = (response) => {
  if (response.status() !== 200) {
    throw new Error("Unexpected owned service status.");
  }
  return response.json();
};
const session = async (context, origin, fingerprint) => {
  const value = await payload(
    await context.request.get(`${origin}/api/session`, {
      headers: { "ClaimGrind-Contract": fingerprint },
    }),
  );
  if (
    value.outcome.kind !== "SUCCEEDED" ||
    !value.outcome.data.authenticated ||
    !value.outcome.data.antiforgeryToken
  ) {
    throw new Error("Owned session was not authenticated.");
  }
  return value.outcome.data.antiforgeryToken;
};
const post = (context, origin, endpoint, fingerprint, csrf) =>
  context.request.post(`${origin}/api/${endpoint}`, {
    headers: {
      "ClaimGrind-Contract": fingerprint,
      "X-ClaimGrind-Antiforgery": csrf,
      Origin: origin,
    },
    data: {},
  });
const owner = async (context, origin, fingerprint, csrf) => {
  const value = await payload(await post(context, origin, "context", fingerprint, csrf));
  if (
    value.outcome.kind !== "SUCCEEDED" ||
    value.outcome.data.requester.kind !== "ACTIVE" ||
    !value.outcome.data.requester.capabilities.includes("MANAGE_ACCESS") ||
    !value.outcome.data.requester.capabilities.includes("REGISTER") ||
    !value.outcome.data.requester.capabilities.includes("RECORD_PAYMENT") ||
    !value.outcome.data.requester.capabilities.includes("STEWARD") ||
    value.outcome.data.requester.self.displayName.kind !== "NAMED" ||
    value.outcome.data.requester.self.displayName.value !== "Authored deployment owner"
  ) {
    throw new Error("Fresh owner people was not initialized with its evaluation roles.");
  }
  return value.outcome.data.requester;
};
const openProvider = async (page, origin, language) => {
  const address = new URL("/auth/login", origin);
  if (language !== undefined) {
    address.searchParams.set("language", language);
  }
  let response = await page.goto(address.href);
  if (response?.status() === 429) {
    // The evaluation image allows five challenges per one-minute window.
    // Keep the production limiter in the test path.
    await new Promise((resolve) => {
      setTimeout(resolve, 61_000);
    });
    response = await page.goto(address.href);
  }
  if (response?.status() !== 200) {
    throw new Error("A new provider challenge must reach its credential form.");
  }
};

const login = async (context, origin, provider) => {
  const page = await context.newPage();
  const preferences = {
    version: 1,
    language: "ar",
    displayLocale: "de-DE",
    mode: "system",
    accent: "blue",
  };
  await page.addInitScript(
    ({ appOrigin, preferred }) => {
      if (
        location.origin === appOrigin &&
        localStorage.getItem("claimgrind.presentation.v1") === null
      ) {
        localStorage.setItem("claimgrind.presentation.v1", JSON.stringify(preferred));
      }
    },
    { appOrigin: origin, preferred: preferences },
  );
  const challenge = page.waitForRequest((request) =>
    new URL(request.url()).pathname.endsWith("/protocol/openid-connect/auth"),
  );
  const loginHint = page.waitForRequest(
    (request) => new URL(request.url()).pathname === "/auth/login",
  );
  await page.goto(`${origin}/cases`);
  expect(new URL((await loginHint).url()).searchParams.get("language")).toBe("ar");
  const authorization = new URL((await challenge).url());
  expect(authorization.origin).toBe(provider);
  expect(authorization.searchParams.has("request_uri")).toBe(true);
  await page.waitForURL((url) => url.origin === provider);
  await expect(page.locator("html")).toHaveAttribute("lang", "ar");
  const selection = page.locator("#login-select-toggle");
  await expect(selection.locator("option")).toHaveCount(9);
  const latvian = await selection
    .locator("option")
    .evaluateAll((options) =>
      options
        .map((option) => option.value)
        .find((value) => new URL(value, location.origin).searchParams.get("kc_locale") === "lv"),
    );
  if (latvian === undefined) {
    throw new Error("The provider must offer an explicit Latvian locale.");
  }
  await selection.selectOption(latvian);
  await expect(page.locator("html")).toHaveAttribute("lang", "lv");
  process.stdout.write(
    "An Arabic app hint reached the provider through PAR. Explicit Latvian took precedence.\n",
  );
  await page.locator("#username").fill("owner");
  await page.locator("#password").fill("intentionally-wrong-synthetic-password");
  await page.locator("#kc-login").click();
  await expect(page.locator("#password")).toBeVisible();
  const denied = await payload(
    await context.request.get(`${origin}/api/session`, {
      headers: { "ClaimGrind-Contract": consumerContractIdentity },
    }),
  );
  if (denied.outcome.kind !== "SUCCEEDED" || denied.outcome.data.authenticated) {
    throw new Error("The wrong synthetic credentials must leave the browser signed out.");
  }
  process.stdout.write("The provider refused the wrong synthetic credentials.\n");
  try {
    await signInOwner(
      page,
      configuration,
      (url) => url.origin === origin && ["/", "/people", "/cases"].includes(url.pathname),
    );
    await expect(page.locator("html")).toHaveAttribute("lang", "ar");
    expect(
      await page.evaluate(() => JSON.parse(localStorage.getItem("claimgrind.presentation.v1"))),
    ).toEqual(preferences);
  } finally {
    await page.close();
  }
};
// Every system has its own font. A wide one shows on each of them what does not fit a narrow screen.
// Browsers draw a lone `monospace` smaller, but not when it is named twice.
const verifyProviderWidth = async (page) => {
  const beyond = () =>
    page.evaluate(() => Math.max(0, document.documentElement.scrollWidth - innerWidth));
  expect(await beyond()).toBe(0);
  const wide = await page.addStyleTag({
    content: "* { font-family: monospace, monospace !important; }",
  });
  expect(await beyond()).toBe(0);
  await wide.evaluate((style) => {
    style.remove();
  });
};
const verifyProviderAppearance = async (page, dark) => {
  await page.keyboard.press("Tab");
  const username = page.locator("#username");
  await username.focus();
  await expect(username).toBeFocused();
  const appearance = await page.locator("#kc-login").evaluate((button) => ({
    token: getComputedStyle(document.documentElement).getPropertyValue("--cc-accent-solid").trim(),
    background: getComputedStyle(button).backgroundColor,
    font: getComputedStyle(button).fontFamily,
    headingFont: getComputedStyle(document.querySelector("#kc-header-wrapper")).fontFamily,
    focus: (() => {
      const field = document.querySelector("#username");
      const style = getComputedStyle(field);
      return [
        field.matches(":focus-visible"),
        style.outlineStyle,
        style.outlineWidth,
        style.outlineColor,
      ];
    })(),
    sheets: [...document.styleSheets].map(({ href }) => href),
  }));
  expect(appearance.token).toBe(dark ? "#a0c6fe" : "#0f52ab");
  expect(appearance.background).toBe(dark ? "rgb(160, 198, 254)" : "rgb(15, 82, 171)");
  expect(appearance.font).toMatch(/^system-ui,.*Noto Sans Arabic/u);
  expect(appearance.headingFont).toMatch(/^system-ui,.*Noto Sans Arabic/u);
  expect(appearance.focus).toEqual([
    true,
    "solid",
    "2px",
    dark ? "rgb(160, 198, 254)" : "rgb(32, 104, 203)",
  ]);
  if (
    appearance.sheets.findIndex((url) => url?.endsWith("/css/styles.css")) < 0 ||
    appearance.sheets.findIndex((url) => url?.endsWith("/css/styles.css")) >=
      appearance.sheets.findIndex((url) => url?.endsWith("/css/claimgrind.css"))
  ) {
    throw new Error("The inherited and branded provider styles must render in order.");
  }
};
const sourceMark = readFileSync(new URL("../public/brand.svg", import.meta.url));
const verifyMarkResponse = async (response) => {
  expect(response.status()).toBe(200);
  expect(response.headers()["content-type"]).toContain("image/svg+xml");
  expect(await response.body()).toEqual(sourceMark);
};

const markGeometry = (host, pseudoElement) =>
  host.evaluate((element, pseudo) => {
    const style = getComputedStyle(element, pseudo);
    const box = element.getBoundingClientRect();
    const width = parseFloat(style.width);
    const height = parseFloat(style.height);
    let x = box.left;
    if (pseudo !== null) {
      const headerStyle = getComputedStyle(element);
      const text = document.createRange();
      text.selectNodeContents(element);
      const wordmark = text.getBoundingClientRect();
      const gap = parseFloat(headerStyle.columnGap);
      x = headerStyle.direction === "ltr" ? wordmark.left - gap - width : wordmark.right + gap;
    }
    const sides = ["Top", "Right", "Bottom", "Left"];
    return {
      clip: {
        x,
        y: pseudo === null ? box.top : box.top + (box.height - height) / 2,
        width,
        height,
      },
      clean:
        sides.every((side) => parseFloat(style[`border${side}Width`]) === 0) &&
        style.borderRadius === "0px" &&
        style.filter === "none" &&
        style.clipPath === "none",
    };
  }, pseudoElement);

const markPixels = async (page, clip) => {
  const png = await page.screenshot({ clip });
  return page.evaluate(async (bytes) => {
    const bitmap = await createImageBitmap(
      new Blob([Uint8Array.from(bytes)], { type: "image/png" }),
    );
    const canvas = document.createElement("canvas");
    canvas.width = bitmap.width;
    canvas.height = bitmap.height;
    const context = canvas.getContext("2d");
    context.drawImage(bitmap, 0, 0);
    const brightness = (x, y) => {
      const [r, g, b] = context.getImageData(
        Math.floor(x * bitmap.width),
        Math.floor(y * bitmap.height),
        1,
        1,
      ).data;
      return (r + g + b) / 3;
    };
    return {
      frame: brightness(0.5, 0.035),
      letter: brightness(0.17, 0.5),
      interior: brightness(0.5, 0.5),
      surround: brightness(0.02, 0.02),
    };
  }, Array.from(png));
};

const verifyRenderedMark = async (page, host, pseudo, mode) => {
  await expect(host).toBeVisible();
  const { clip, clean } = await markGeometry(host, pseudo);
  expect(clean, "Consumer mark frame").toBe(true);
  expect([clip.width, clip.height], "Rendered mark dimensions in CSS pixels").toEqual([44, 44]);
  const ink = await markPixels(page, clip);
  expect(Math.abs(ink.frame - ink.letter), "The frame and C use the same ink").toBeLessThan(40);
  expect(Math.abs(ink.frame - ink.interior), "Frame contrast against the SVG fill").toBeGreaterThan(
    120,
  );
  expect(Math.abs(ink.frame - ink.surround), "Frame contrast against the page").toBeGreaterThan(
    100,
  );
  if (mode !== "forced") {
    expect(ink.frame > ink.interior, "Artwork follows the surrounding color scheme").toBe(
      mode === "dark",
    );
  }
};

const verifyWebMark = async (context, origin) => {
  const page = await context.newPage();
  try {
    const served = page.waitForResponse((response) => response.url() === `${origin}/brand.svg`);
    await page.goto(`${origin}/cases`);
    await verifyMarkResponse(await served);
    const mark = page.locator(".workspace-sidebar img.product-mark");
    await expect(mark).toHaveAttribute("alt", "");
    await expect(page.locator(".workspace-sidebar .product-name")).toHaveAccessibleName(
      "ClaimGrind",
    );
    for (const mode of ["light", "dark", "forced"]) {
      await page.emulateMedia({
        colorScheme: mode === "dark" ? "dark" : "light",
        forcedColors: mode === "forced" ? "active" : "none",
      });
      await verifyRenderedMark(page, mark, null, mode);
    }
    // A consumer frame changes the painted mark even when the fetched bytes match.
    await mark.evaluate((element) => {
      element.style.border = "2px solid red";
    });
    expect((await markGeometry(mark, null)).clean).toBe(false);
    await mark.evaluate((element) => element.removeAttribute("style"));
    await page.evaluate(() => {
      const key = "claimgrind.presentation.v1";
      const preferences = JSON.parse(localStorage.getItem(key));
      localStorage.setItem(key, JSON.stringify({ ...preferences, accent: "green" }));
    });
    await page.emulateMedia({ forcedColors: "none" });
    await page.reload();
    await expect(page.locator("html")).toHaveAttribute("data-accent", "green");
    await verifyRenderedMark(page, mark, null, "light");
    process.stdout.write(
      "Rendered Web mark in light, dark, forced colors and a user accent. The consumer-border control was rejected.\n",
    );
  } catch (error) {
    process.stderr.write(`Web brand check failed: ${error.message.split("\n")[0]}.\n`);
    throw error;
  } finally {
    await page.close();
  }
};

const verifyProviderBrand = async (page, language) => {
  if (language === "en" || language === "ar") {
    const header = page.locator("#kc-header-wrapper");
    await expect(header).toHaveText("ClaimGrind");
    await verifyRenderedMark(page, header, "::before", language === "ar" ? "dark" : "light");
    if (language === "en") {
      await page.emulateMedia({ forcedColors: "active" });
      await verifyRenderedMark(page, header, "::before", "forced");
      await page.emulateMedia({ forcedColors: "none" });
    }
  }
  if (language === "en") {
    await expect(page.locator("#kc-page-title")).toHaveText("Sign in to ClaimGrind");
    await expect(page.locator("#kc-login")).toHaveAccessibleName("Sign in");
    const top = await page
      .locator(".pf-v5-c-login__main")
      .evaluate((card) => getComputedStyle(card).borderTopWidth);
    expect(top).toBe("0px");
  }
};

// The passkey step must be one press away from the first page, by keyboard too, and under a name.
const verifyPasskeyButton = async (page) => {
  const languageNames = await page.locator("#login-select-toggle option").allInnerTexts();
  expect(languageNames.filter((name) => /^[a-z]{2}(-|$)/u.test(name.trim()))).toEqual([]);
  const button = page.locator("#claimgrind-passkey-button");
  const label = (await button.innerText()).trim();
  expect(label).not.toMatch(/^$|doAuthenticate/u);
  await page.locator("#username").focus();
  await page.keyboard.press("Shift+Tab");
  await expect(button).toBeFocused();
  await Promise.all([page.waitForEvent("load"), page.keyboard.press("Enter")]);
  await expect(page.locator("#authenticateWebAuthnButton")).toBeVisible();
  return label;
};
const verifyProviderTheme = async (browser, origin, provider, languages) => {
  const passkeyLabels = new Set();
  for (const [index, language] of languages.entries()) {
    // Do not overrun the real five-per-minute app challenge window in a clean installation.
    if (index === 5) {
      await new Promise((resolve) => {
        setTimeout(resolve, 61_000);
      });
    }
    const context = await passkeyContext(browser, {
      ignoreHTTPSErrors: true,
      locale: "en-US",
      viewport: { width: 320, height: 720 },
      colorScheme: language === "ar" ? "dark" : "light",
    });
    try {
      const page = await context.newPage();
      let brandedStyles = false;
      const brandedMark = page.waitForResponse((response) => {
        const url = new URL(response.url());
        return url.origin === provider && url.pathname.endsWith("/img/brand.svg");
      });
      page.on("response", (response) => {
        const url = new URL(response.url());
        if (url.origin === provider && url.pathname.endsWith("/css/claimgrind.css")) {
          brandedStyles = response.ok();
        }
      });
      // English in a fresh context is the no-hint control.
      await openProvider(page, origin, language === "en" ? undefined : language);
      if (!brandedStyles || new URL(page.url()).origin !== provider) {
        throw new Error(
          "The configured identity provider must serve the ClaimGrind login stylesheet.",
        );
      }
      await expect(page.locator("html")).toHaveAttribute("lang", language);
      await expect(page.locator("html")).toHaveAttribute("dir", language === "ar" ? "rtl" : "ltr");
      await expect(page.locator("#login-select-toggle option")).toHaveCount(9);
      await expect(page.locator("#username")).toHaveAttribute("autocomplete", "username");
      await expect(page.locator("#password")).toHaveAttribute("autocomplete", "current-password");
      await expect(page.locator("#kc-login")).toBeVisible();
      await verifyProviderAppearance(page, language === "ar");
      await verifyProviderWidth(page);
      await verifyMarkResponse(await brandedMark);
      await verifyProviderBrand(page, language);
      passkeyLabels.add(await verifyPasskeyButton(page));
      process.stdout.write(
        `Rendered provider locale ${language} (form, direction, inherited and branded styles).\n`,
      );
    } catch (error) {
      process.stderr.write(
        `Provider theme check failed in ${language}: ${error.message.split("\n")[0]}.\n`,
      );
      throw error;
    } finally {
      await context.close();
    }
  }
  if (passkeyLabels.size !== languages.length) {
    throw new Error("The passkey button must be named in every language of its own.");
  }
  process.stdout.write(`Rendered identity provider locales: ${languages.join(", ")}.\n`);
};
const verifyCliTheme = async (browser, provider) => {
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
    // The owner's first sign-in, which replaces the password and enrols TOTP; later ones use both.
    await enrolOwner(page, configuration, (url) => url.href.startsWith(`${redirect}/?`));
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

const qualify = async (origin, provider, ca) => {
  const fingerprint = consumerContractIdentity;
  if (!/^[0-9a-f]{64}$/u.test(fingerprint)) {
    throw new Error("Invalid generated consumer-contract identity.");
  }
  const browser = await chromium.launch({ headless: true });
  try {
    // Only this synthetic browser ignores fixture certificates. Readiness verifies the explicit CA and hostnames.
    const languages = presentationLanguages.filter(
      (language) => language !== presentationPseudolanguage,
    );
    await verifyProviderTheme(browser, origin, provider, languages);
    await verifyCliTheme(browser, provider);
    await verifyOtherRealm(browser, origin, provider);
    const context = await passkeyContext(browser, { ignoreHTTPSErrors: true });
    await login(context, origin, provider);
    await verifyWebMark(context, origin);
    progress("owner-context");
    const csrf = await session(context, origin, fingerprint);
    const dateFormat = new Intl.DateTimeFormat("sv-SE", { timeZone: businessZone });
    const before = dateFormat.format(new Date());
    const requester = await owner(context, origin, fingerprint, csrf);
    expect([before, dateFormat.format(new Date())]).toContain(requester.businessDate);
    const opening = requester.offers.find((offer) => offer.kind === "case.open");
    expect(opening).toBeDefined();
    expect(opening.editable).not.toContain("field:caseReference");
    progress("first-case");
    const input = {
      operationId: operationId(),
      task: "case.open",
      binding: { kind: "CASE", expectedRevision: 0 },
      inputs: {
        "field:incidentDate": requester.businessDate,
        "field:receivedDate": requester.businessDate,
        "field:incidentCountry": "LV",
        "input:parties": [
          {
            "input:partyRole": "CLAIMANT",
            "input:partyName": "Synthetic deployment claimant",
          },
          {
            "input:partyRole": "INSURER",
            "input:partyName": "Synthetic deployment insurer",
          },
        ],
        "field:claimedAmount": "100",
        "field:claimedCurrency": "EUR",
      },
    };
    const submit = (endpoint, submission) =>
      context.request.post(`${origin}/api/${endpoint}`, {
        headers: {
          "ClaimGrind-Contract": fingerprint,
          "ClaimGrind-Installation": requester.installationId,
          "X-ClaimGrind-Antiforgery": csrf,
          Origin: origin,
        },
        data: submission,
      });
    const write = async (endpoint) => payload(await submit(endpoint, input));
    const preview = (await write("operation.preview")).outcome;
    expect(preview.kind).toBe("REVIEWED");
    expect(preview.data.review.target).toEqual({ kind: "OPENING" });
    for (const reference of ["DEPLOYMENT-001", null]) {
      const denied = await submit("operation.execute", {
        ...input,
        inputs: { ...input.inputs, "field:caseReference": reference },
      });
      expect(denied.status()).toBe(400);
      expect(await denied.json()).toEqual({
        hostFailure: {
          code: "INPUT_INVALID",
          phase: "NOT_STARTED",
          problem: { location: "BODY", pointer: "/inputs", reason: "MEMBER_UNKNOWN" },
        },
      });
    }
    const acceptance = (await write("operation.execute")).outcome;
    expect(acceptance.kind).toBe("ACCEPTED");
    expect(acceptance.data.subject.caseId).toBe(input.operationId);
    expect(acceptance.data.subject.caseReference).toMatch(
      /^CC-[0-9A-HJKMNP-TV-Z]{4}(?:-[0-9A-HJKMNP-TV-Z]{4}){3}-[0-9]{2}$/u,
    );
    progress("restart");
    writeOtherRealm(origin, "Replacement realm import must be skipped");
    // The one-shot import runs again before Keycloak: it must skip the existing realm.
    compose("run", "--rm", "--no-deps", "-T", "identity-import");
    compose("restart", "identity", "writer", "web");
    expectImportConsumed();
    progress("restart-readiness");
    await awaitReady(origin, ca);
    progress("restart-issuer");
    await awaitReady(provider, ca, "/realms/claimgrind/.well-known/openid-configuration");
    await awaitIdentity();
    progress("restart-login");
    await verifyProviderTheme(browser, origin, provider, languages);
    await verifyOtherRealm(browser, origin, provider);
    process.stdout.write(
      "The imported stock-theme realm retained its existing display name despite a conflicting import file.\n",
    );
    progress("restart-session");
    await owner(context, origin, fingerprint, csrf);
    await session(context, origin, fingerprint);
    progress("logout");
    await payload(await post(context, origin, "session.logout", fingerprint, csrf));
    const ended = await payload(
      await context.request.get(`${origin}/api/session`, {
        headers: { "ClaimGrind-Contract": fingerprint },
      }),
    );
    if (ended.outcome.data.authenticated) {
      throw new Error("Owned logout retained its session.");
    }
    await context.close();
  } finally {
    await browser.close();
  }
};
const cleanup = () => {
  if (project === undefined && existsSync(path.join(configuration, "compose.env"))) {
    project = settings().CLAIMGRIND_COMPOSE_PROJECT;
  }
  if (project === undefined) {
    return;
  }
  compose("down", "--volumes", "--remove-orphans", "--rmi", "local", "--timeout", "20");
  const values = settings();
  if (!/^[0-9]+$/u.test(values.CLAIMGRIND_UID) || !/^[0-9]+$/u.test(values.CLAIMGRIND_GID)) {
    throw new Error("Invalid generated cleanup identity.");
  }
  command(
    "docker",
    [
      "run",
      "--rm",
      "--name",
      `${project}-cleanup`,
      "--label",
      `claimgrind.configuration=${project}`,
      "--network",
      "none",
      "--read-only",
      "--mount",
      `type=bind,"source=${configuration.replaceAll('"', '""')}",target=/config`,
      "--user",
      "0",
      "--entrypoint",
      "/bin/sh",
      cleanupImage,
      "-c",
      `chown -R ${values.CLAIMGRIND_UID}:${values.CLAIMGRIND_GID} /config`,
    ],
    60_000,
  );
};
let failed = false;
if (process.argv[4] === "cleanup") {
  try {
    cleanup();
  } catch {
    failed = true;
  }
  process.exit(failed ? 1 : 0);
}
try {
  progress("configure");
  const webPort = await port();
  let identityPort = await port();
  while (identityPort === webPort) {
    identityPort = await port();
  }
  command(
    "bash",
    [
      path.join(root, "deployment/configure-local.sh"),
      configuration,
      "Authored deployment owner",
      businessZone,
      String(webPort),
      String(identityPort),
    ],
    120_000,
  );
  project = settings().CLAIMGRIND_COMPOSE_PROJECT;
  const origin = `https://claimgrind.localhost:${webPort}`;
  writeOtherRealm(origin, otherRealmName);
  progress("build-and-start");
  command(
    "bash",
    [path.join(root, "eng/source-archive.sh"), path.join(root, "SOURCE.tar.gz")],
    120_000,
  );
  compose("build");
  progress("readiness-negative");
  rejectUnstartedIdentity();
  progress("build-and-start");
  // Administration is profiled: initialize explicitly, then `up` starts only the serving stack.
  compose("run", "--rm", "-T", "administration");
  compose("up", "--no-build", "--detach", "--wait", "--wait-timeout", "240");
  qualifyIdentityMemory();
  expectImportConsumed();
  const ca = readFileSync(path.join(configuration, "ca.pem"));
  await awaitReady(origin, ca);
  const provider = `https://identity.localhost:${identityPort}`;
  await awaitReady(provider, ca, "/realms/claimgrind/.well-known/openid-configuration");
  await awaitIdentity();
  progress("owner-login");
  await qualify(origin, provider, ca);
  progress("qualified");
} catch (error) {
  failed = true;
  recordPlace(error);
  process.stderr.write(`Fresh deployment qualification failed during ${stage}.\n`);
  if (project !== undefined) {
    try {
      compose("logs", "--no-color", "--timestamps");
      const container = compose("ps", "--all", "--quiet", "web").trim();
      if (/^[a-f0-9]{64}$/u.test(container)) {
        command("docker", ["inspect", "--format", "{{json .State}}", container], 60_000);
      }
    } catch {
      process.stderr.write("Owned deployment logs could not be retained.\n");
    }
  }
} finally {
  try {
    cleanup();
  } catch {
    failed = true;
    process.stderr.write("Fresh deployment cleanup failed for the owned project.\n");
  }
}
process.exitCode = failed ? 1 : 0;
