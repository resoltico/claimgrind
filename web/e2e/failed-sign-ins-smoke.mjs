// Sends sign-ins of a name that no account has to the evaluation provider, and requires each to be
// refused. Usage: failed-sign-ins-smoke.mjs PROVIDER COUNT
import { request } from "@playwright/test";
import { cliAuthorization } from "./identity-sign-in.mjs";

const [provider, count] = process.argv.slice(2);
if (!/^[1-9][0-9]*$/u.test(count ?? "")) {
  throw new Error("Supply the provider and a count.");
}
const context = await request.newContext({ ignoreHTTPSErrors: true });
try {
  let page = await context.get(cliAuthorization(provider));
  for (let attempt = 0; attempt < Number(count); attempt += 1) {
    const action = /<form[^>]*id="kc-form-login"[^>]*action="([^"]+)"/u.exec(
      await page.text(),
    )?.[1];
    if (action === undefined) {
      throw new Error("The provider showed no login form.");
    }
    page = await context.post(action.replaceAll("&amp;", "&"), {
      form: { username: `nobody-${attempt}`, password: "synthetic wrong password" },
    });
    if (page.status() !== 200 || !(await page.text()).includes('id="kc-form-login"')) {
      throw new Error(`A sign-in of an unknown name was answered ${page.status()}.`);
    }
  }
} finally {
  await context.dispose();
}
