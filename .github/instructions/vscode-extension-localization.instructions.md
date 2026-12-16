---
applyTo: "extension/**"
---

# VS Code extension localization review

The full rules and examples are in the [Localization](../../docs/contributing.md#localization) and [Translator notes](../../docs/contributing.md#translator-notes) sections of `docs/contributing.md`. Use them when reviewing changes under `extension/`, and flag these problems:

- **Hardcoded user-facing text.** Notifications, prompts, quick picks, input boxes, tree items, tooltips, status text and error messages shown to users must come from `vscode.l10n.t` in `extension/src/loc/strings.ts`. Manifest text in `extension/package.json` must be a `%key%` token defined in `extension/package.nls.json`. Raw error text such as `err.message` shown in a notification counts as hardcoded. Log output, telemetry and IDs don't need localizing.
- **Missing or weak translator notes.** A new `vscode.l10n.t` call, or one whose English message changed, needs a one-line `comment` in the object form (`vscode.l10n.t({ message, args, comment })`). Don't ask for a note when only the arguments changed or an existing call moved: adding a note to an already translated string changes its key and drops the translation. A new or changed `package.nls.json` entry needs a `comment` array. The note says where the text appears and explains every placeholder. Keys used by top-level manifest fields, such as `extension.description`, stay plain strings.
- **Commands, command links and URLs inside translatable text.** Pass commands, `command:` links, setting IDs, CLI subcommands and URLs to `vscode.l10n.t` as `args` placeholders so translators can't change them. Welcome views and walkthrough descriptions in `package.nls.json` don't support placeholders, so a link there has to stay in the text. Its note must tell translators to keep the `[text](target)` form and translate only the link text.
- **Casual edits to existing runtime strings.** For `vscode.l10n.t`, the English message and the comment together are the lookup key. Changing either one drops the existing translation until OneLoc retranslates it. Flag edits that look unintentional, and never accept hand-edited `<target>` values in `extension/loc/xlf/*.xlf`.
