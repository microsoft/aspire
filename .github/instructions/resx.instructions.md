---
applyTo: "src/**/*.resx"
---

# English resource strings

Every new or changed string in a neutral `.resx` file under `src/` (one with a matching `*.Designer.cs`) needs a `<comment>` translator note in the same change. Translators see only the note and the text, so the note must give them what they can't infer:

- Where the text appears, for example "Button in a Dashboard Resources row" or "CLI error after `aspire add` fails".
- For a short or ambiguous label, whether it names an action or describes a state.
- Each `{N}` placeholder by index, even when it's formatted as `{0:N2}`, with what it contains and an example.
- Any markup or formatting in the value, such as Markdown, Spectre.Console markup, or HTML, and which syntax must stay unchanged.
- What each placeholder contains when it holds a command, flag, URL, or other literal.

Keep commands, flags, fixed URLs, and other text that must not be translated out of the value. Leave them out of the message if they aren't needed; otherwise pass them from code as numbered placeholders, as `{1}` does below, so translators can move them within the sentence.

```xml
<data name="FollowLogsHint" xml:space="preserve">
  <value>To follow logs for {0}, run {1}.</value>
  <comment>CLI hint after a resource starts. {0} is the resource name (for example, api). {1} is the runnable command (for example, aspire logs api --follow); keep it unchanged.</comment>
</data>
```

Also update the matching `*.Designer.cs` and let the build update the `xlf` files; don't edit `*.xlf` by hand. `dotnet build` reports `RESXNOTE001` at the entry when a new or changed string has no note or its note skips a placeholder, in local and CI builds. A string whose key and English value match a baseline entry isn't reported, so still write its note. Build the project before you push. Fix it by writing the note; don't add entries to `eng/ResxTranslatorNotes/baseline.txt`. See [Translator notes](../../docs/contributing.md#translator-notes) for more guidance.
