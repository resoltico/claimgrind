/** Whether Playwright refused to launch because the browser is not installed. */
export const missingBrowser = (error) =>
  typeof error?.message === "string" && error.message.includes("Executable doesn't exist");
