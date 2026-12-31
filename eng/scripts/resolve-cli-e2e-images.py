#!/usr/bin/env python3
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

"""Resolve which prebuilt CLI E2E Docker images a split test job needs.

Each image is a 400-700 MB artifact and a PR run has more than a hundred split
CLI E2E jobs, so a job downloads only the images its test class uses. Prints
GitHub Actions step outputs on stdout:

    dotnet=true
    polyglot=false
    java=false
    go=true

Images are selected from the C# source of the single class selected by
--filter-class. Jobs that do not select exactly one class (for example
quarantine or outerloop runs filtered by trait) get every image. A wrong
selection is not silent: CliE2ETestHelpers fails a test that asks for an image
the job did not load (see ASPIRE_E2E_REQUIRE_PREBUILT_IMAGES).

The source is tokenized rather than matched line by line, so line breaks,
comments and string contents do not change the result.
"""

import argparse
import os
import re
import shlex
import sys

IMAGE_NAMES = ("dotnet", "polyglot", "java", "go")
VARIANT_IMAGES = {
    "DotNet": "dotnet",
    "Polyglot": "polyglot",
    "PolyglotJava": "java",
    "PolyglotGo": "go",
}
TERMINAL_METHOD = "CreateDockerTestTerminal"
OPT_OUT_ATTRIBUTES = ("NoPrebuiltCliE2EImages", "NoPrebuiltCliE2EImagesAttribute")
TYPE_KEYWORDS = ("class", "record", "struct", "interface")

_IDENTIFIER = re.compile(r"@?[A-Za-z_][A-Za-z0-9_]*")
_NUMBER = re.compile(r"[0-9][0-9A-Za-z_]*")
# String literal prefixes: "", @"", $"", $@"", @$"", """raw""", $$"""raw""".
_STRING_START = re.compile(r'(\$*)(@?)(\$*)"')


def _skip_quoted(src, i, quote):
    """Skip a regular string or char literal whose opening quote is at i."""
    i += 1
    while i < len(src):
        if src[i] == "\\":
            i += 2
        elif src[i] == quote:
            return i + 1
        else:
            i += 1
    return i


def _skip_string(src, i, match):
    """Skip the string literal that starts at i and return the index after it."""
    dollars = len(match.group(1)) + len(match.group(3))
    verbatim = bool(match.group(2))
    quote = match.end() - 1
    quote_count = 0
    while quote + quote_count < len(src) and src[quote + quote_count] == '"':
        quote_count += 1

    if not verbatim and quote_count >= 3:
        # Raw string: ends at the next run of the same number of quotes.
        end = src.find('"' * quote_count, quote + quote_count)
        return len(src) if end < 0 else end + quote_count

    j = quote + 1
    while j < len(src):
        c = src[j]
        if verbatim and c == '"' and src.startswith('""', j):
            j += 2
        elif c == '"':
            return j + 1
        elif not verbatim and c == "\\":
            j += 2
        elif dollars and c == "{":
            if src.startswith("{{", j):
                j += 2
            else:
                # Interpolation hole: code that can contain strings and braces.
                _, j = _scan(src, j + 1, stop_at_closing_brace=True)
        else:
            j += 1
    return j


def _scan(src, i=0, stop_at_closing_brace=False):
    """Tokenize C# code into identifiers and punctuation, dropping comments and literals."""
    tokens = []
    depth = 0
    n = len(src)
    while i < n:
        c = src[i]
        if c.isspace():
            i += 1
        elif src.startswith("//", i):
            end = src.find("\n", i)
            i = n if end < 0 else end
        elif src.startswith("/*", i):
            end = src.find("*/", i + 2)
            i = n if end < 0 else end + 2
        elif (match := _STRING_START.match(src, i)) is not None:
            i = _skip_string(src, i, match)
            tokens.append('""')
        elif c == "'":
            i = _skip_quoted(src, i, "'")
            tokens.append("''")
        elif (match := _IDENTIFIER.match(src, i)) is not None:
            tokens.append(match.group(0).lstrip("@"))
            i = match.end()
        elif (match := _NUMBER.match(src, i)) is not None:
            tokens.append(match.group(0))
            i = match.end()
        else:
            if stop_at_closing_brace:
                if c == "{":
                    depth += 1
                elif c == "}":
                    if depth == 0:
                        return tokens, i + 1
                    depth -= 1
            tokens.append(c)
            i += 1
    return tokens, i


def tokenize(path):
    with open(path, encoding="utf-8-sig") as f:
        return _scan(f.read())[0]


def declared_types(tokens):
    return {
        tokens[k + 1]
        for k in range(len(tokens) - 1)
        if tokens[k] in TYPE_KEYWORDS and _IDENTIFIER.fullmatch(tokens[k + 1])
    }


MODIFIERS = {
    "public", "internal", "private", "protected", "file", "static", "sealed", "abstract",
    "partial", "readonly", "unsafe", "new", "ref",
}


def class_declarations(tokens, name):
    """Return (attributes, declaration) token lists for each declaration of type `name`.

    `attributes` holds the attribute lists directly in front of the declaration, and
    `declaration` runs from the type keyword through the end of its body, for example:
        [Collection(X)] [NoPrebuiltCliE2EImages] public sealed partial class Name(...) : Base { ... }
        ^-------------- attributes -----------^                ^---------- declaration ----------^
    Other types in the same file are excluded, so their attributes and terminal calls do
    not affect the selected class.
    """
    declarations = []
    for k in range(len(tokens) - 1):
        if tokens[k] not in TYPE_KEYWORDS or tokens[k + 1] != name:
            continue

        # Walk back over modifiers and complete [...] attribute lists.
        attributes = []
        start = k
        while start > 0:
            previous = tokens[start - 1]
            if previous in MODIFIERS:
                start -= 1
            elif previous == "]":
                depth = 0
                j = start - 1
                while j >= 0:
                    if tokens[j] == "]":
                        depth += 1
                    elif tokens[j] == "[":
                        depth -= 1
                        if depth == 0:
                            break
                    j -= 1
                if j < 0:
                    break
                attributes = tokens[j:start] + attributes
                start = j
            else:
                break

        # The body starts at the first "{" outside the primary constructor and base
        # arguments; a record declared without a body ends at ";".
        end = len(tokens)
        depth = 0
        j = k + 2
        while j < len(tokens):
            token = tokens[j]
            if token in "([":
                depth += 1
            elif token in ")]":
                depth -= 1
            elif depth == 0 and token == ";":
                end = j + 1
                break
            elif depth == 0 and token == "{":
                braces = 0
                while j < len(tokens):
                    if tokens[j] == "{":
                        braces += 1
                    elif tokens[j] == "}":
                        braces -= 1
                        if braces == 0:
                            break
                    j += 1
                end = j + 1
                break
            j += 1

        declarations.append((attributes, tokens[k:end]))
    return declarations


def variant_references(tokens):
    """Images named by DockerfileVariant.<Name> anywhere in the tokens."""
    return {
        VARIANT_IMAGES[tokens[k + 2]]
        for k in range(len(tokens) - 2)
        if tokens[k] == "DockerfileVariant" and tokens[k + 1] == "." and tokens[k + 2] in VARIANT_IMAGES
    }


def _split_arguments(tokens, open_paren):
    """Split a call's argument list at top-level commas; None when unbalanced."""
    arguments = [[]]
    depth = 0
    for k in range(open_paren + 1, len(tokens)):
        token = tokens[k]
        if token in "([{":
            depth += 1
        elif token in ")]}":
            if depth == 0:
                return arguments if token == ")" else None
            depth -= 1
        elif token == "," and depth == 0:
            arguments.append([])
            continue
        arguments[-1].append(token)
    return None


def _is_non_dotnet_variant_literal(tokens):
    """True for [Qualifier.]DockerfileVariant.Polyglot, .PolyglotJava or .PolyglotGo."""
    if len(tokens) < 3 or tokens[-3:-1] != ["DockerfileVariant", "."]:
        return False
    if tokens[-1] not in VARIANT_IMAGES or VARIANT_IMAGES[tokens[-1]] == "dotnet":
        return False
    qualifier = tokens[:-3]
    # A qualifier is a dotted name such as CliE2ETestHelpers. or Aspire.Cli.EndToEnd.Tests.Helpers.CliE2ETestHelpers.
    return all(
        (t == "." if index % 2 else _IDENTIFIER.fullmatch(t) is not None)
        for index, t in enumerate(qualifier)
    ) and len(qualifier) % 2 == 0


def terminal_calls(tokens):
    """Yield, for each CreateDockerTestTerminal call, whether it provably uses a non-DotNet image.

    A call is provably non-DotNet only when exactly one top-level argument is the
    named argument `variant:` and its value is a single non-DotNet literal:
        CreateDockerTestTerminal(repoRoot, strategy, output, variant: CliE2ETestHelpers.DockerfileVariant.PolyglotGo)
    The DotNet default (no variant), positional arguments, variables, conditional
    expressions, `variant:` nested inside another argument, and unbalanced
    argument lists all keep the DotNet image.
    """
    for k in range(len(tokens) - 1):
        if tokens[k] != TERMINAL_METHOD or tokens[k + 1] != "(":
            continue
        # Skip the method declaration: `internal static Hex1bTerminal CreateDockerTestTerminal(`.
        if k > 0 and tokens[k - 1] == "Hex1bTerminal":
            continue
        arguments = _split_arguments(tokens, k + 1)
        variant_values = [
            argument[2:]
            for argument in arguments or []
            if argument[:2] == ["variant", ":"]
        ]
        yield arguments is not None and len(variant_values) == 1 and _is_non_dotnet_variant_literal(variant_values[0])


def is_test_file(tokens):
    return any(
        tokens[k] == "[" and tokens[k + 1] in ("Fact", "Theory")
        for k in range(len(tokens) - 1)
    )


def selected_class(test_args):
    """The class name of the job's single --filter-class, or an explanation of why there is none."""
    # Tokenize the same way the runner does (.github/workflows/parse-command-line.py),
    # so quoted options such as "--filter-class" count as class filters too.
    try:
        arguments = shlex.split(test_args, posix=True)
    except ValueError as error:
        return None, f"cannot parse test arguments: {error}"

    class_filters = []
    for index, argument in enumerate(arguments):
        if argument == "--filter-class":
            class_filters.append(arguments[index + 1] if index + 1 < len(arguments) else "")
        elif argument.startswith("--filter-class="):
            class_filters.append(argument.split("=", 1)[1])

    if len(class_filters) != 1:
        return None, f"expected exactly one --filter-class, found {len(class_filters)}"

    class_name = class_filters[0].rsplit(".", 1)[-1]
    if not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", class_name):
        return None, f"class filter '{class_filters[0]}' does not name a single class"
    return class_name, None


def resolve(tests_dir, test_args):
    """Return (images, explanation) for the job."""
    every_image = set(IMAGE_NAMES)
    class_name, problem = selected_class(test_args)
    if class_name is None:
        return every_image, f"{problem}; requiring every CLI E2E image"

    sources = {}
    for root, _, files in os.walk(tests_dir):
        for name in files:
            if name.endswith(".cs"):
                path = os.path.join(root, name)
                sources[path] = tokenize(path)

    # Partial classes can span files, so collect every declaration of the class. Only the
    # declarations count: other types in the same files can need different images.
    class_files = []
    attribute_tokens = []
    class_tokens = []
    for path in sorted(sources):
        declarations = class_declarations(sources[path], class_name)
        if declarations:
            class_files.append(path)
        for attributes, declaration in declarations:
            attribute_tokens += attributes
            class_tokens += declaration
    if not class_files:
        return every_image, f"no source file declares '{class_name}'; requiring every CLI E2E image"

    if any(attribute in attribute_tokens for attribute in OPT_OUT_ATTRIBUTES):
        return set(), f"{class_name} is marked [NoPrebuiltCliE2EImages]"

    # Over-selecting a non-DotNet image only costs a download, so any reference selects it.
    images = variant_references(class_tokens) - {"dotnet"}
    calls = list(terminal_calls(class_tokens))
    needs_dotnet = not calls or not all(calls)

    # Shared helpers such as ConfigSourceTestContext create terminals on behalf of the
    # classes that use them: types declared in non-test files that call CreateDockerTestTerminal.
    for path, tokens in sources.items():
        if path in class_files or is_test_file(tokens) or not any(True for _ in terminal_calls(tokens)):
            continue
        used_helpers = declared_types(tokens) & set(class_tokens)
        if used_helpers:
            needs_dotnet = True
            images |= variant_references(tokens) - {"dotnet"}
            print(f"{class_name} uses {', '.join(sorted(used_helpers))} ({path}).", file=sys.stderr)

    if needs_dotnet:
        images.add("dotnet")
    return images, f"resolved for {class_name} from {', '.join(class_files)}"


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--tests-dir", required=True, help="Directory containing the CLI E2E test sources.")
    parser.add_argument("--test-args", required=True, help='Extra test arguments of the job, for example --filter-class "Aspire.Cli.EndToEnd.Tests.SmokeTests".')
    options = parser.parse_args()
    if not os.path.isdir(options.tests_dir):
        parser.error(f"tests directory not found: {options.tests_dir}")

    images, explanation = resolve(options.tests_dir, options.test_args)
    print(f"CLI E2E images: {explanation}.", file=sys.stderr)
    for image in IMAGE_NAMES:
        print(f"{image}={'true' if image in images else 'false'}")


if __name__ == "__main__":
    main()
