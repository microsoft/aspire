const { readFileSync } = require('node:fs');
const { join, relative, sep } = require('node:path');
const ts = require('typescript');

const notificationApis = new Set(['showErrorMessage', 'showWarningMessage', 'showInformationMessage']);
const optionFields = {
    showInputBox: ['title', 'prompt', 'placeHolder'],
    showWorkspaceFolderPick: ['placeHolder'],
    showOpenDialog: ['title', 'openLabel'],
    showSaveDialog: ['title', 'saveLabel'],
    withProgress: ['title'],
};
const quickInputFields = {
    createQuickPick: ['title', 'placeholder'],
    createInputBox: ['title', 'placeholder', 'prompt'],
};
const runtimeKeyPrefix = 'aspire-vscode.strings.';
// Older catalog names predate the convention of using the export name as the key.
const runtimeKeyAliases = {
    error: 'errorMessage',
    yes: 'yesLabel',
    no: 'noLabel',
    addressError: 'rpcServerAddressError',
    launchingRunWithDirectory: 'launchingWithDirectory',
    launchingRunWithAppHost: 'launchingWithAppHost',
};

function sourcePath(extensionRoot, file) {
    return relative(extensionRoot, file).split(sep).join('/');
}

function createPromptRule(extensionRoot) {
    return {
        meta: {
            type: 'problem',
            schema: [{
                type: 'object',
                additionalProperties: {
                    type: 'object',
                    additionalProperties: { type: 'integer', minimum: 1 },
                },
            }],
            messages: {
                hardcoded: 'Use src/loc/strings.ts for {{target}}: {{text}}',
            },
        },
        create(context) {
            const source = context.sourceCode;
            const file = sourcePath(extensionRoot, context.filename);
            const remaining = new Map(Object.entries(context.options[0]?.[file] ?? {}));

            function definition(identifier) {
                for (let scope = source.getScope(identifier); scope; scope = scope.upper) {
                    const variable = scope.set.get(identifier.name);
                    if (variable) {
                        return variable.defs.length === 1 ? variable.defs[0] : undefined;
                    }
                }
            }

            function propertyName(node) {
                const key = node.property ?? node.key;
                if (!node.computed && key.type === 'Identifier') {
                    return key.name;
                }
                if (key.type === 'Literal' && typeof key.value === 'string') {
                    return key.value;
                }
            }

            function isVSCodeImport(node, importedName) {
                if (node.type !== 'Identifier') {
                    return false;
                }
                const def = definition(node);
                if (def?.type !== 'ImportBinding' || def.parent.source.value !== 'vscode') {
                    return false;
                }
                return importedName === undefined
                    ? def.node.type === 'ImportNamespaceSpecifier'
                    : def.node.type === 'ImportSpecifier' && def.node.imported.name === importedName;
            }

            function vscodeApi(node, namespace) {
                if (node.type !== 'CallExpression' || node.callee.type !== 'MemberExpression') {
                    return;
                }
                const receiver = node.callee.object;
                if (isVSCodeImport(receiver, namespace) ||
                    (receiver.type === 'MemberExpression' && propertyName(receiver) === namespace && isVSCodeImport(receiver.object))) {
                    return propertyName(node.callee);
                }
            }

            const visiting = new Set();

            function visitLocalValue(node, visit) {
                if (!node) {
                    return;
                }
                if (node.type === 'Identifier') {
                    const def = definition(node);
                    if (def?.type === 'Variable' && def.parent.kind === 'const' &&
                        def.node.id.type === 'Identifier' && !visiting.has(def)) {
                        visiting.add(def);
                        visitLocalValue(def.node.init, visit);
                        visiting.delete(def);
                    }
                } else if (['TSAsExpression', 'TSSatisfiesExpression', 'TSTypeAssertion', 'TSNonNullExpression'].includes(node.type)) {
                    visitLocalValue(node.expression, visit);
                } else if (node.type === 'ConditionalExpression') {
                    visitLocalValue(node.consequent, visit);
                    visitLocalValue(node.alternate, visit);
                } else if (node.type === 'LogicalExpression') {
                    if (node.operator !== '&&') {
                        visitLocalValue(node.left, visit);
                    }
                    visitLocalValue(node.right, visit);
                } else {
                    visit(node);
                }
            }

            function report(node, target, text) {
                const key = `${target}: ${text}`;
                const count = remaining.get(key) ?? 0;
                if (count > 0) {
                    remaining.set(key, count - 1);
                } else {
                    context.report({ node, messageId: 'hardcoded', data: { target, text } });
                }
            }

            function checkText(expression, target) {
                visitLocalValue(expression, node => {
                    if (node.type === 'Literal' && typeof node.value === 'string' && node.value.trim()) {
                        report(node, target, node.value);
                    } else if (node.type === 'TemplateLiteral') {
                        if (node.quasis.some(quasi => quasi.value.cooked?.trim())) {
                            report(node, target, source.getText(node).replaceAll('\r\n', '\n'));
                        } else {
                            for (const expression of node.expressions) {
                                checkText(expression, target);
                            }
                        }
                    } else if (node.type === 'BinaryExpression' && node.operator === '+') {
                        checkText(node.left, target);
                        checkText(node.right, target);
                    } else if (file !== 'src/loc/strings.ts' && vscodeApi(node, 'l10n') === 't') {
                        checkText(node.arguments[0], target);
                        checkFields(node.arguments[0], ['message'], target);
                    }
                });
            }

            function checkFields(expression, fields, target) {
                visitLocalValue(expression, node => {
                    if (node.type !== 'ObjectExpression') {
                        return;
                    }
                    for (const property of node.properties) {
                        if (property.type === 'SpreadElement') {
                            checkFields(property.argument, fields, target);
                        } else {
                            const field = propertyName(property);
                            if (fields.includes(field)) {
                                checkText(property.value, `${target}.${field}`);
                            }
                        }
                    }
                });
            }

            function checkItems(expression, visit) {
                visitLocalValue(expression, node => {
                    if (node.type === 'ArrayExpression') {
                        for (const item of node.elements) {
                            if (item?.type === 'SpreadElement') {
                                checkItems(item.argument, visit);
                            } else if (item) {
                                visit(item);
                            }
                        }
                    }
                });
            }

            function checkQuickPickItems(expression, target) {
                checkItems(expression, item => {
                    checkText(item, target);
                    checkFields(item, ['label', 'description', 'detail'], target);
                });
            }

            return {
                CallExpression(node) {
                    const api = vscodeApi(node, 'window');
                    if (notificationApis.has(api)) {
                        checkText(node.arguments[0], `${api} message`);
                        function checkAction(arg) {
                            checkText(arg, `${api} action`);
                            checkFields(arg, ['detail', 'title'], `${api} options/action`);
                        }
                        for (const arg of node.arguments.slice(1)) {
                            if (arg.type === 'SpreadElement') {
                                checkItems(arg.argument, checkAction);
                            } else {
                                checkAction(arg);
                            }
                        }
                    } else if (api === 'showQuickPick') {
                        checkFields(node.arguments[1], ['title', 'placeHolder'], `${api} options`);
                        checkQuickPickItems(node.arguments[0], `${api} item`);
                    } else if (Object.hasOwn(optionFields, api)) {
                        checkFields(node.arguments[0], optionFields[api], `${api} options`);
                    } else if (api === 'setStatusBarMessage' || api === 'createOutputChannel') {
                        checkText(node.arguments[0], `${api} label`);
                    }
                },
                AssignmentExpression(node) {
                    if (node.operator !== '=' || node.left.type !== 'MemberExpression') {
                        return;
                    }
                    const field = propertyName(node.left);
                    visitLocalValue(node.left.object, receiver => {
                        const api = vscodeApi(receiver, 'window');
                        if (Object.hasOwn(quickInputFields, api) && quickInputFields[api].includes(field)) {
                            checkText(node.right, `${api}.${field}`);
                        } else if (api === 'createQuickPick' && field === 'items') {
                            checkQuickPickItems(node.right, `${api} item`);
                        }
                    });
                },
            };
        },
    };
}

function findManifestIssues(manifest, catalog, sources, knownUnused = []) {
    const used = new Set();
    const issues = [];

    function visitManifest(value, path) {
        if (typeof value === 'string') {
            // VS Code substitutes a whole value like "%commands.start.title%", not substrings.
            const key = /^%([^%]+)%$/.exec(value)?.[1];
            if (key) {
                used.add(key);
                if (!Object.hasOwn(catalog, key)) {
                    issues.push(`package.json ${path} references missing package.nls.json key ${JSON.stringify(key)}.`);
                }
            }
        } else if (Array.isArray(value)) {
            value.forEach((item, i) => visitManifest(item, `${path}[${i}]`));
        } else if (value !== null && typeof value === 'object') {
            for (const [name, child] of Object.entries(value)) {
                visitManifest(child, path ? `${path}.${name}` : name);
            }
        }
    }

    visitManifest(manifest, '');

    const runtimeExports = new Set();
    for (const [file, text] of Object.entries(sources)) {
        const source = ts.createSourceFile(file, text, ts.ScriptTarget.Latest);
        function visitSource(node) {
            if (ts.isStringLiteralLike(node) && Object.hasOwn(catalog, node.text)) {
                used.add(node.text);
            }
            ts.forEachChild(node, visitSource);
        }
        visitSource(source);

        if (file === 'src/loc/strings.ts') {
            for (const statement of source.statements) {
                if (ts.isVariableStatement(statement) && statement.modifiers?.some(m => m.kind === ts.SyntaxKind.ExportKeyword)) {
                    for (const declaration of statement.declarationList.declarations) {
                        if (ts.isIdentifier(declaration.name)) {
                            runtimeExports.add(declaration.name.text);
                        }
                    }
                }
            }
        }
    }
    for (const name of runtimeExports) {
        used.add(runtimeKeyPrefix + name);
    }
    for (const [key, name] of Object.entries(runtimeKeyAliases)) {
        if (runtimeExports.has(name)) {
            used.add(runtimeKeyPrefix + key);
        }
    }

    const allowed = new Set(knownUnused);
    for (const key of Object.keys(catalog).sort()) {
        if (!used.has(key) && !allowed.has(key)) {
            issues.push(`Unused package.nls.json key ${JSON.stringify(key)}.`);
        }
    }
    return issues;
}

function createManifestRule(extensionRoot, knownUnused) {
    return {
        meta: {
            type: 'problem',
            schema: [],
            messages: { catalog: '{{issue}}' },
        },
        create(context) {
            return {
                Program() {
                    const manifest = JSON.parse(readFileSync(join(extensionRoot, 'package.json'), 'utf8'));
                    const catalog = JSON.parse(readFileSync(join(extensionRoot, 'package.nls.json'), 'utf8'));
                    const files = ts.sys.readDirectory(join(extensionRoot, 'src'), ['.ts'], ['**/test/**', '**/test-e2e/**']);
                    const sources = Object.fromEntries(files
                        .filter(file => !file.endsWith('.d.ts'))
                        .map(file => [sourcePath(extensionRoot, file), readFileSync(file, 'utf8')]));
                    sources['src/loc/strings.ts'] = context.sourceCode.text;
                    for (const issue of findManifestIssues(manifest, catalog, sources, knownUnused)) {
                        context.report({ loc: { line: 1, column: 0 }, messageId: 'catalog', data: { issue } });
                    }
                },
            };
        },
    };
}

module.exports = { createPromptRule, createManifestRule, findManifestIssues };
