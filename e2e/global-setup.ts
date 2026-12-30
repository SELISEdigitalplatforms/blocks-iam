import fs from "fs";
import path from "path";

/**
 * Point the locally-served Blocks IAM at itself (:5001), not the remote host.
 *
 * The built index.html carries runtime config in `window.__BLOCKS_ENV__`. The
 * .NET host bakes `BLOCKS_IAM_BASE_URL` from the Mongo secret, which is the
 * deployed host WITHOUT a port (https://dev-iam.blocksdevelopers.com).
 * When we run IAM locally on :5001, the SPA would then send its API calls to
 * the remote host, so the console shows no local data. This patches the
 * served index.html so BLOCKS_IAM_BASE_URL === E2E_BASE_URL.
 *
 * Idempotent and order-independent: it rewrites the concrete value (or the
 * `__BLOCKS_IAM_BASE_URL__` placeholder), so it holds whether it runs before or
 * after the host's own startup replacement. Because the command in
 * playwright.config.ts is `run.sh -b` (no FE rebuild), nothing overwrites it.
 */
export default function globalSetup() {
  const baseURL = process.env.E2E_BASE_URL?.replace(/\/$/, "");
  if (!baseURL) return; // playwright.config.ts already throws when unset

  const indexHtml = path.resolve(__dirname, "../server/Api/wwwroot/index.html");
  // One descriptor for the read and the write, so the file cannot be swapped in between.
  const fd = openIfExists(indexHtml);
  if (fd === undefined) {
    const isLocalTarget = /localhost|127\.0\.0\.1|:5000|:5001/.test(baseURL);
    if (isLocalTarget) {
      console.warn(
        `[e2e] index.html not found at ${indexHtml} — skipping BLOCKS_IAM_BASE_URL patch. ` +
          `Build the FE first (cd client && npm run build, or run.sh -a).`,
      );
    }
    return;
  }

  try {
    const original = fs.readFileSync(fd, "utf8");
    const patched = original.replace(/(BLOCKS_IAM_BASE_URL:\s*")([^"]*)(")/g, `$1${baseURL}$3`);

    if (patched === original) {
      console.log(`[e2e] BLOCKS_IAM_BASE_URL already "${baseURL}" — no patch needed.`);
      return;
    }

    fs.ftruncateSync(fd, 0);
    fs.writeSync(fd, patched, 0, "utf8");
    console.log(`[e2e] Patched BLOCKS_IAM_BASE_URL -> "${baseURL}" in served index.html.`);
  } finally {
    fs.closeSync(fd);
  }
}

/** Opens a file for reading and writing, or returns undefined when it does not exist. */
function openIfExists(file: string): number | undefined {
  try {
    return fs.openSync(file, "r+");
  } catch (error) {
    if ((error as NodeJS.ErrnoException).code === "ENOENT") return undefined;
    throw error;
  }
}
