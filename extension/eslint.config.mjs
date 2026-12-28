import typescriptEslint from "@typescript-eslint/eslint-plugin";
import tsParser from "@typescript-eslint/parser";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import localizationLint from "./scripts/localization-lint.cjs";

const extensionRoot = fileURLToPath(new URL(".", import.meta.url));
const baseline = JSON.parse(readFileSync(new URL("./scripts/localization-lint-baseline.json", import.meta.url), "utf8"));
// Helpers that pass their arguments on to a notification or prompt, so the prompt rule checks
// their text too. List text arguments by position, or a field of an options argument:
//   showNotice: ["0", "1.title"] checks showNotice(text, { title }).
const promptWrappers = {};
const localization = {
    rules: {
        "no-hardcoded-prompts": localizationLint.createPromptRule(extensionRoot),
        "manifest-catalog": localizationLint.createManifestRule(extensionRoot),
    },
};

export default [{
    files: ["**/*.ts"],
}, {
    plugins: {
        "@typescript-eslint": typescriptEslint,
    },

    languageOptions: {
        parser: tsParser,
        ecmaVersion: 2022,
        sourceType: "module",
    },

    rules: {
        "@typescript-eslint/naming-convention": ["warn", {
            selector: "import",
            format: ["camelCase", "PascalCase"],
        }],

        curly: "warn",
        eqeqeq: ["warn", "always", {"null": "ignore"}],
        "no-throw-literal": "warn",
        semi: "warn",
    },
}, {
    files: ["src/**/*.ts"],
    ignores: ["src/test/**", "src/test-e2e/**", "src/**/*.d.ts"],
    plugins: { localization },
    rules: {
        "localization/no-hardcoded-prompts": ["error", baseline.hardcodedPrompts, { wrappers: promptWrappers }],
    },
}, {
    // Check the manifest catalog once during the normal `eslint src` run.
    files: ["src/loc/strings.ts"],
    rules: {
        "localization/manifest-catalog": ["error", baseline.unusedCatalogKeys],
    },
}];