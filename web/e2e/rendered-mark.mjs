// The product mark as it is drawn: in the Web app from its file, at the provider from a stylesheet.
import { readFileSync } from "node:fs";
import process from "node:process";
import { expect } from "@playwright/test";

const sourceMark = readFileSync(new URL("../public/brand.svg", import.meta.url));
export const verifyMarkResponse = async (response) => {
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

export const verifyRenderedMark = async (page, host, pseudo, mode) => {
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

export const verifyWebMark = async (context, origin) => {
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
