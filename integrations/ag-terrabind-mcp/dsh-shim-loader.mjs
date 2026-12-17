// ESM loader hook: intercepts `@deepseek-ai/dsh-tools` so dsh-terrabind-tools/lib/index.js
// can be imported directly without installing DSH or modifying the upstream file.
const SHIM_DATA_URL =
  'data:text/javascript,' +
  encodeURIComponent('export const defineTool = (opts) => opts;\n');

export async function resolve(specifier, context, nextResolve) {
  if (specifier === '@deepseek-ai/dsh-tools') {
    return { url: SHIM_DATA_URL, shortCircuit: true };
  }
  return nextResolve(specifier, context);
}
