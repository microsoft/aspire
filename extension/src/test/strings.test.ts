import * as assert from 'assert';
import * as fs from 'fs';
import * as path from 'path';
import * as ts from 'typescript';
import * as locStrings from '../loc/strings';
import { defaultConfigurationNameForWorkspaceFolder, launchingWithAppHost, launchingWithDirectory } from '../loc/strings';
import { collapseWhitespace, equalsOrdinalIgnoreCase, escapeCodicons, formatText } from '../utils/strings';
import { readPackageNlsMessages } from './testHelpers';

suite('utils/strings tests', () => {
    test('uses a localized language-neutral .NET debugger display name', () => {
        assert.strictEqual(locStrings.dotnetDisplayName('Worker.fsproj'), '.NET: Worker.fsproj');
    });

    test('Node Functions inspector failure is a runtime string', () => {
        assert.strictEqual(locStrings.azureFunctionsNodeInspectorPortAllocationFailed, 'Failed to allocate a Node inspector port.');
    });

    test('Deno process timeouts are runtime strings', () => {
        const expectedStrings = {
            denoAppHostProcessIdentificationTimedOut: 'Timed out while identifying Deno AppHost processes.',
            denoAppHostCleanupTimedOut: 'Timed out while confirming Deno AppHost process cleanup.',
        };

        for (const [name, message] of Object.entries(expectedStrings)) {
            assert.strictEqual((locStrings as Record<string, unknown>)[name], message);
        }
    });

    test('launch profile guidance keeps command names and profile type intact', () => {
        assert.strictEqual(
            locStrings.dotNetRunFileBasedExecutableProfileFallback('local', 'app.cs'),
            "The default launch profile 'local' is an Executable profile, so dotnet run-api does not return the file-based app app.cs; launching it with dotnet run without debugger attach. Breakpoints will not be hit for this resource.");
        assert.strictEqual(
            locStrings.appHostLifecycleLaunchProfileRequiresRun,
            'Launch profiles are only supported for the run command.');
        assert.strictEqual(
            locStrings.debuggerSetupNotification('Go'),
            'Set up Go debugging support to debug resources in this app.');
    });

    test('Functions launch errors keep commands, options and property names intact', () => {
        assert.deepStrictEqual(
            [
                locStrings.azureFunctionsPowerShellShimArgument,
                locStrings.azureFunctionsTemporaryFolderCharacters('C:\\Temp%'),
                locStrings.azureFunctionsJsonOutputFileInUse('/tmp/worker.json'),
                locStrings.azureFunctionsJsonOutputFileHeldByStoppedLaunch('/tmp/worker.json'),
                locStrings.azureFunctionsJsonOutputFileUnresolvedLink('/tmp/alias.json'),
                locStrings.azureFunctionsInvalidExternalBuildConfiguration,
                locStrings.azureFunctionsExternalBuildEvaluationFailed('Functions.csproj'),
                locStrings.azureFunctionsUnsupportedSdkInvocation,
                locStrings.azureFunctionsSdkEndpointConflict,
            ],
            [
                'Azure Functions launch arguments containing "%" or "!" cannot be preserved through a Windows .cmd or .bat shim. Remove these characters or select a Core Tools command that is not a Windows command shim.',
                'The temporary folder "C:\\Temp%" contains "%" or "!", which cmd.exe and Windows .cmd or .bat shims can\'t pass to Azure Functions Core Tools. Set the TEMP environment variable to a folder without these characters, then restart VS Code.',
                'Another running Azure Functions launch already uses the --json-output-file "/tmp/worker.json". Launches that run at the same time, such as replicas, can\'t share this file. Remove --json-output-file from the project\'s RunArguments, the launch profile, and the resource arguments, or run a single replica.',
                'The Azure Functions host from a stopped launch that uses the --json-output-file "/tmp/worker.json" hasn\'t exited. End that host\'s Core Tools process, then start the resource again. To avoid waiting for a stopped host, remove --json-output-file from the project\'s RunArguments, the launch profile, and the resource arguments.',
                'The --json-output-file "/tmp/alias.json" is a symbolic link that doesn\'t lead to an existing file, so Aspire can\'t tell which file the Azure Functions host will write. Create the file that the link points to, or set --json-output-file to that file\'s path instead of the link.',
                'The Azure Functions external-build launch configuration is invalid. An absolute project path and build working directory, suppress_build=true, and valid optional build configuration and environment are required. Aspire will not rebuild the project.',
                'Could not evaluate the prebuilt Azure Functions project Functions.csproj using its supplied build context. Check the project and build settings. Aspire will not rebuild the project.',
                'The prebuilt Azure Functions project must use func start, func host start, or cmd /C func start as its SDK run command. Other launch commands are not supported. Aspire will not rebuild the project.',
                'The prebuilt Azure Functions project defines port or HTTPS settings in SDK RunArguments that do not match the Aspire endpoint. Configure endpoint settings in the launch profile or AppHost instead. Aspire will not rebuild the project.',
            ]);
    });

	test('formatText formats correctly ', () => {
        const input = 'This is a test :ice: :rocket: :bug: :microscope: :linked_paperclips: :chart_increasing: :chart_decreasing: :locked_with_key: :play_button: :check_mark: :cross_mark: :hammer_and_wrench:';
        const expectedOutput = 'This is a test 🧊 🚀 🐛 🔬 🔗 📈 📉 🔒 ▶️ ✅ ❌ 🛠️';
        const result = formatText(input);
        assert.strictEqual(result, expectedOutput);

        const inputWithUnknownEmoji = 'This is a test :unknown_emoji:';
        const expectedOutputWithUnknownEmoji = 'This is a test :unknown_emoji:';
        const resultWithUnknownEmoji = formatText(inputWithUnknownEmoji);
        assert.strictEqual(resultWithUnknownEmoji, expectedOutputWithUnknownEmoji);

        const inputWithNoEmojis = 'This is a test without emojis.';
        const expectedOutputWithNoEmojis = 'This is a test without emojis.';
        const resultWithNoEmojis = formatText(inputWithNoEmojis);
        assert.strictEqual(resultWithNoEmojis, expectedOutputWithNoEmojis);
	});

    for (const [left, right, expected] of [
        ['', '', true],
        ['Api', 'API', true],
        ['Api', 'Other', false],
        ['\u00e9', '\u00c9', true],
        ['\u00df', 'ss', false],
        ['\ufb03', 'ffi', false],
        ['\u0131', 'I', false],
        ['\u017f', 'S', false],
        ['\u0130', 'i', false],
        ['\u{10428}', '\u{10400}', true],
        ['\u00df', '\u00df', true],
    ] as const) {
        test(`equalsOrdinalIgnoreCase matches ordinal casing for ${JSON.stringify(left)} and ${JSON.stringify(right)}`, () => {
            assert.strictEqual(equalsOrdinalIgnoreCase(left, right), expected);
            assert.strictEqual(equalsOrdinalIgnoreCase(right, left), expected);
        });
    }

    test('collapseWhitespace renders multi-line CLI status as a single line', () => {
        assert.strictEqual(collapseWhitespace('  Building\n  the AppHost\r\n\tnow  '), 'Building the AppHost now');
        assert.strictEqual(collapseWhitespace('Building...'), 'Building...');
        assert.strictEqual(collapseWhitespace('   '), '');
    });

    test('escapeCodicons stops untrusted text from injecting status bar icons', () => {
        // VS Code renders `$(name)` as an icon in the status bar and in window progress, so CLI
        // controlled status text could otherwise draw an arbitrary (or spinning) icon.
        assert.strictEqual(escapeCodicons('Building $(error) now'), 'Building \\$(error) now');
        assert.strictEqual(escapeCodicons('Building $(myExt-Icon~spin) now'), 'Building \\$(myExt-Icon~spin) now');
        assert.strictEqual(escapeCodicons('$(sync~spin)$(bug)'), '\\$(sync~spin)\\$(bug)');
        // An already escaped sequence must not be double escaped, otherwise the backslash shows up.
        assert.strictEqual(escapeCodicons('Building \\$(error) now'), 'Building \\$(error) now');
        assert.strictEqual(escapeCodicons('Running $(step one)'), 'Running $(step one)');
        assert.strictEqual(escapeCodicons('Cost is $5 (approx)'), 'Cost is $5 (approx)');
    });

    test('copy AppHost path loc strings are registered', () => {
        const extensionRoot = path.resolve(__dirname, '..', '..');
        const stringsSource = fs.readFileSync(path.join(extensionRoot, 'src', 'loc', 'strings.ts'), 'utf8');

        const expectedStrings = {
            appHostPathCopiedToClipboard: 'AppHost path copied to clipboard.',
            appHostPathInvalid: 'Could not determine the AppHost path to copy.',
        };

        for (const [name, value] of Object.entries(expectedStrings)) {
            // Match the declaration tolerantly so formatting differences do not matter. The literal
            // value is regex-escaped so the test still fails if the registered string changes.
            const escapedValue = value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
            const declaration = new RegExp(
                `export\\s+const\\s+${name}\\s*=\\s*vscode\\.l10n\\.t\\(\\s*(['"\`])${escapedValue}\\1\\s*\\)`);
            assert.match(stringsSource, declaration, `Expected ${name} to be registered in strings.ts with the value "${value}".`);
        }
    });

    test('resource source command and failure copy are localized', () => {
        const extensionRoot = path.resolve(__dirname, '..', '..');
        const packageNls = readPackageNlsMessages(extensionRoot);

        assert.strictEqual(packageNls['command.openResourceSource'], 'Open resource source');
        assert.strictEqual(locStrings.resourceSourceNotFound, 'Could not determine the resource source to open.');
        assert.strictEqual(locStrings.resourceSourceOpenFailed('frontend.ts'), 'Failed to open resource source: frontend.ts');
        assert.strictEqual(locStrings.resourceSourceOutsideWorkspace('frontend'), 'Resource source is outside the current workspace: frontend. Add its folder to the workspace to reveal it in Explorer.');
    });

    test('editor assistance invocation and confirmation copy is localized', () => {
        const extensionRoot = path.resolve(__dirname, '..', '..');
        const stringsSource = fs.readFileSync(path.join(extensionRoot, 'src', 'loc', 'strings.ts'), 'utf8');
        const packageNls = readPackageNlsMessages(extensionRoot);
        const expectedStrings = {
            editorAssistanceOpenDashboardInvocationMessage: 'Opening Aspire Dashboard for {0}...',
            editorAssistanceOpenOutputConfirmationTitle: 'Open the VS Code Output panel and select the Aspire Extension output channel',
            editorAssistanceOpenOutputConfirmationMessage: 'This opens the VS Code Output panel and selects the Aspire Extension output channel.',
            editorAssistanceOpenOutputInvocationMessage: 'Opening the VS Code Output panel and selecting the Aspire Extension output channel...',
        };

        for (const [name, value] of Object.entries(expectedStrings)) {
            assert.ok(
                stringsSource.includes(`vscode.l10n.t('${value}'`),
                `Expected ${name} to register "${value}" in strings.ts.`);
        }

        assert.strictEqual(expectedStrings.editorAssistanceOpenOutputConfirmationMessage.includes('focused'), false);
        assert.strictEqual(expectedStrings.editorAssistanceOpenOutputInvocationMessage.includes('focused'), false);

        // Every Open Output surface must say exactly what happens: the VS Code Output panel opens
        // and the Aspire Extension output channel is selected within it. Guard both TypeScript-side
        // surfaces (invocation and confirmation) and the package.nls.json model/user descriptions so
        // none of the five drift back to the older, vaguer "Aspire Output view" wording.
        const openOutputCopy = {
            editorAssistanceOpenOutputConfirmationTitle: expectedStrings.editorAssistanceOpenOutputConfirmationTitle,
            editorAssistanceOpenOutputConfirmationMessage: expectedStrings.editorAssistanceOpenOutputConfirmationMessage,
            editorAssistanceOpenOutputInvocationMessage: expectedStrings.editorAssistanceOpenOutputInvocationMessage,
            'languageModelTool.aspireOpenOutput.modelDescription': packageNls['languageModelTool.aspireOpenOutput.modelDescription'],
            'languageModelTool.aspireOpenOutput.userDescription': packageNls['languageModelTool.aspireOpenOutput.userDescription'],
        };
        for (const [name, value] of Object.entries(openOutputCopy)) {
            assert.ok(value.includes('VS Code Output panel'), `Expected ${name} to mention the VS Code Output panel.`);
            assert.ok(value.includes('Aspire Extension output channel'), `Expected ${name} to mention the Aspire Extension output channel.`);
        }
    });

    test('AppHost isolation compatibility loc strings are registered', () => {
        const extensionRoot = path.resolve(__dirname, '..', '..');
        const stringsSource = fs.readFileSync(path.join(extensionRoot, 'src', 'loc', 'strings.ts'), 'utf8');
        const runtimeStrings = locStrings as Record<string, unknown>;

        const expectedStrings = {
            appHostLifecycleIsolationModeNotSupported: 'The selected Aspire CLI does not support the requested isolation mode.',
            appHostLifecycleIsolationCapabilityCouldNotBeVerified: 'The selected Aspire CLI isolation capability could not be verified.',
        };

        for (const [name, value] of Object.entries(expectedStrings)) {
            assert.strictEqual(runtimeStrings[name], value, `Expected ${name} to be exported from strings.ts.`);

            const escapedValue = value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
            const declaration = new RegExp(
                `export\\s+const\\s+${name}\\s*=\\s*vscode\\.l10n\\.t\\(\\s*(['"\`])${escapedValue}\\1\\s*\\)`);
            assert.match(stringsSource, declaration, `Expected ${name} to be registered in strings.ts with the value "${value}".`);
        }
    });

    test('managed browser debugging loc strings format their arguments', () => {
        assert.strictEqual(
            locStrings.blazorWasmDebugRelayFailed,
            'Could not prepare Blazor WebAssembly debugging. See the Aspire output for details, then try again.');
        assert.strictEqual(
            locStrings.csharpExtensionMissingForBlazorDebugging('ms-dotnettools.csharp', '2.145.15-prerelease'),
            'Debugging this Blazor client requires ms-dotnettools.csharp version 2.145.15-prerelease or later. Install the C# extension, then start debugging again.');
        assert.strictEqual(
            locStrings.csharpExtensionOutdatedForBlazorDebugging('ms-dotnettools.csharp', '2.145.14', '2.145.15-prerelease'),
            'Debugging this Blazor client requires ms-dotnettools.csharp version 2.145.15-prerelease or later. Installed version: 2.145.14. Update the C# extension, then start debugging again.');
        assert.strictEqual(
            locStrings.missingBlazorClientProject('/workspace/Client.csproj'),
            "The Blazor client project '/workspace/Client.csproj' does not exist. Restore or rebuild the AppHost, then start debugging again.");
    });

    test('Set up Aspire loc strings match the manifest wording', () => {
        const extensionRoot = path.resolve(__dirname, '..', '..');
        const packageNls = readPackageNlsMessages(extensionRoot);
        const runtimeStrings = locStrings as Record<string, unknown>;

        const expectedStrings = {
            createWithAspirePlaceholder: 'Choose how to set up Aspire',
            createNewAspireAppLabel: 'Create a new Aspire app',
            createNewAspireAppDescription: 'Start a greenfield application in a new directory using an Aspire template.',
            addAspireToWorkspaceLabel: 'Add Aspire to this workspace',
            addAspireToWorkspaceDescription: 'Add an AppHost and Aspire configuration alongside applications already in this workspace.',
        };

        for (const [name, value] of Object.entries(expectedStrings)) {
            assert.strictEqual(runtimeStrings[name], value, `Expected ${name} to be exported from strings.ts.`);
        }

        assert.strictEqual(packageNls['command.createWithAspire'], 'Set up Aspire');
        assert.strictEqual(
            packageNls['views.appHosts.welcome'],
            'No Aspire AppHosts detected in this workspace.\n[Set up Aspire](command:aspire-vscode.createWithAspire)');
    });

    test('debugger setup strings use neutral wording for missing or disabled extensions', () => {
        const extensionRoot = path.resolve(__dirname, '..', '..');
        const packageNls = readPackageNlsMessages(extensionRoot);

        assert.strictEqual(packageNls['command.installDebuggerExtension'], 'Set up debugger support');
        assert.strictEqual(locStrings.debuggerSetupAction, 'Set Up');
        assert.strictEqual(
            locStrings.rustDebuggerExtensionNotInstalled('vadimcn.vscode-lldb'),
            'Rust AppHosts require native debugger support. Set up vadimcn.vscode-lldb in the Extensions view, then start the AppHost again.');
        assert.strictEqual(
            locStrings.javaDebuggerExtensionNotInstalled('vscjava.vscode-java-debug'),
            'Java AppHosts require Java debugger support. Set up vscjava.vscode-java-debug in the Extensions view, then start the AppHost again.');
        assert.strictEqual(
            locStrings.goDebuggerExtensionNotInstalled('golang.go'),
            'Go AppHosts require Go debugger support. Set up golang.go in the Extensions view, then start the AppHost again.');
    });
});

suite('loc/strings tests', () => {
    test('formats workspace-specific default configuration names', () => {
        assert.strictEqual(
            defaultConfigurationNameForWorkspaceFolder('src', 'file:///workspace/repo-with-apphost'),
            'Aspire: Launch default AppHost (src: file:///workspace/repo-with-apphost)');
    });

	test('formats launch messages with the session type', () => {
		assert.deepStrictEqual(
			[
				launchingWithAppHost('debug', '/workspace/apphost.cs'),
				launchingWithAppHost('run', '/workspace/apphost.cs'),
				launchingWithDirectory('debug', '/workspace'),
				launchingWithDirectory('run', '/workspace'),
			],
			[
				'Launching Aspire debug session for AppHost /workspace/apphost.cs...',
				'Launching Aspire run session for AppHost /workspace/apphost.cs...',
				'Launching Aspire debug session using directory /workspace: attempting to determine effective AppHost...',
				'Launching Aspire run session using directory /workspace: attempting to determine effective AppHost...',
			]);
	});

    test('every vscode.l10n.t call matches a key in the runtime translation bundle', () => {
        // VS Code looks up a translation by the runtime message, or "message/comment" when the call has a
        // comment, in l10n/bundle.l10n.<language>.json. Those keys come from `@vscode/l10n-dev export`,
        // which has its own string parser. Evaluate every literal with the TypeScript parser instead and
        // check that the two agree, so a string the exporter misreads (for example a "\u200A" escape)
        // fails here instead of silently shipping in English.
        const extensionRoot = path.resolve(__dirname, '..', '..');
        const bundle = JSON.parse(fs.readFileSync(path.join(extensionRoot, 'l10n', 'bundle.l10n.json'), 'utf8')) as Record<string, unknown>;
        const keys = new Set<string>();
        const problems: string[] = [];

        const sourceFiles = (dir: string): string[] => fs.readdirSync(dir, { withFileTypes: true }).flatMap(entry =>
            entry.isDirectory()
                ? (entry.name === 'test' || entry.name === 'test-e2e' ? [] : sourceFiles(path.join(dir, entry.name)))
                : entry.name.endsWith('.ts') ? [path.join(dir, entry.name)] : []);
        const literal = (node: ts.Node | undefined) =>
            node && (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) ? node.text : undefined;

        // Recognize calls the same way the translator note check does, including `import { l10n as loc }`.
        const { l10nNames, isL10nT }: {
            l10nNames(source: ts.SourceFile): Set<string>;
            isL10nT(callee: ts.Expression, names: Set<string>): boolean;
        } = require(path.join(extensionRoot, 'scripts', 'check-translator-notes.cjs'));

        for (const file of sourceFiles(path.join(extensionRoot, 'src'))) {
            const source = ts.createSourceFile(file, fs.readFileSync(file, 'utf8'), ts.ScriptTarget.Latest, true);
            const names = l10nNames(source);
            const visit = (node: ts.Node): void => {
                if (ts.isCallExpression(node) && isL10nT(node.expression, names)) {
                    const [argument] = node.arguments;
                    const where = `${path.relative(extensionRoot, file)}:${source.getLineAndCharacterOfPosition(node.getStart()).line + 1}`;
                    let key = literal(argument);
                    if (key === undefined && argument && ts.isObjectLiteralExpression(argument)) {
                        const property = (name: string) => argument.properties
                            .find((p): p is ts.PropertyAssignment => ts.isPropertyAssignment(p) && p.name.getText(source) === name)?.initializer;
                        const message = literal(property('message'));
                        const comment = property('comment');
                        const comments = comment && ts.isArrayLiteralExpression(comment) ? comment.elements.map(literal) : [literal(comment)];
                        if (message !== undefined && comments.every(c => c !== undefined)) {
                            key = comment ? `${message}/${comments.join('')}` : message;
                            // OneLoc notes lose their line breaks on import, which would change the key.
                            if (comments.some(c => c!.includes('\n'))) {
                                problems.push(`${where}: keep the translator comment on one line`);
                            }
                        }
                    }

                    if (key === undefined) {
                        problems.push(`${where}: use a string literal or { message, comment } literals so the call can be extracted`);
                    } else {
                        keys.add(key);
                        if (!Object.hasOwn(bundle, key)) {
                            problems.push(`${where}: ${JSON.stringify(key)} isn't in l10n/bundle.l10n.json`);
                        }
                    }
                }
                ts.forEachChild(node, visit);
            };
            visit(source);
        }

        assert.ok(keys.size > 200, `Expected the scan to find the runtime strings, found ${keys.size}.`);
        assert.deepStrictEqual(problems, []);
        assert.deepStrictEqual(Object.keys(bundle).filter(key => !keys.has(key)), [], 'Run "yarn run localize" to refresh l10n/bundle.l10n.json.');
    });
});
