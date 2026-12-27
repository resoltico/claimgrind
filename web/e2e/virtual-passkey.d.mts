import type { Browser, BrowserContext, BrowserContextOptions, Page } from "@playwright/test";

export declare const passkeyContext: (
    browser: Browser,
    options?: BrowserContextOptions,
) => Promise<BrowserContext>;
export declare const requireVirtualPasskey: (page: Page) => Promise<void>;
