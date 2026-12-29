// Reads can contend with a document import. Back off for up to one minute
// (0.2 + 0.4 + 0.8 + 1.6 + 19 × 3 s) and stop on account or view changes.
export async function waitForReadAccess(attempt: number, signal: AbortSignal) {
  signal.throwIfAborted();
  if (attempt >= 23) return false;
  await new Promise<void>((resolve, reject) => {
    const cancel = () => { clearTimeout(timer); reject(signal.reason); };
    const timer = setTimeout(() => {
      signal.removeEventListener('abort', cancel);
      resolve();
    }, Math.min(3000, 200 * 2 ** attempt));
    signal.addEventListener('abort', cancel, { once: true });
  });
  return true;
}
