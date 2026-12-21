import { mkdir } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

// playwright-core from PLAYWRIGHT_CORE (a package directory) when set, otherwise from node resolution;
// the browser from CHROME_PATH when set.
const pw = process.env.PLAYWRIGHT_CORE
  ? await import(pathToFileURL(path.join(process.env.PLAYWRIGHT_CORE, "index.mjs")).href)
  : await import("playwright-core");
const { chromium } = pw.default ?? pw;

const dir = path.dirname(fileURLToPath(import.meta.url));
const outDir = path.resolve(dir, "..");
const pages = [
  "01-preview",
  "02-confirm",
  "03-backups",
  "04-new-installs",
  "05-settings",
  "06-probe",
];

await mkdir(outDir, { recursive: true });
const browser = await chromium.launch(process.env.CHROME_PATH ? { executablePath: process.env.CHROME_PATH } : {});
const context = await browser.newContext({ viewport: { width: 1280, height: 720 }, deviceScaleFactor: 1 });
const page = await context.newPage();

for (const name of pages) {
  await page.goto(pathToFileURL(path.join(dir, name + ".html")).href, { waitUntil: "load" });
  await page.waitForTimeout(150);
  await page.screenshot({ path: path.join(outDir, name + ".png"), type: "png" });
  console.log("Wrote", name + ".png");
}

await browser.close();
