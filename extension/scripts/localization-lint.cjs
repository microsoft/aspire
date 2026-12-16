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

function sourcePath(extensionRoot, file) {
    return relative(extensionRoot, file).split(sep).join('/');
}

function unwrapTypeExpression(node) {
    // ChainExpression wraps optional access such as err?.message.
    while (['TSAsExpression', 'TSSatisfiesExpression', 'TSTypeAssertion', 'TSNonNullExpression', 'ChainExpression'].includes(node?.type)) {
        node = node.expression;
    }
    return node;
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
            }, {
                type: 'object',
                properties: {
                    // Helpers that pass their arguments on to a notification or prompt. Each entry
                    // lists the text arguments by position, or a field of an options argument:
                    //   { showNotice: ['0', '1.title'] } checks showNotice(text, { title }).
                    wrappers: {
                        type: 'object',
                        additionalProperties: {
                            type: 'array',
                            items: { type: 'string', pattern: '^[0-9]+(\\.[A-Za-z_$][A-Za-z0-9_$]*)?$' },
                        },
                    },
                },
                additionalProperties: false,
            }],
            messages: {
                hardcoded: 'Use src/loc/strings.ts for {{target}}: {{text}}',
                rawError: 'Pass error text through a localized string from src/loc/strings.ts for {{target}}: {{text}}',
            },
        },
        create(context) {
            const source = context.sourceCode;
            const file = sourcePath(extensionRoot, context.filename);
            const remaining = new Map(Object.entries(context.options[0]?.[file] ?? {}));
            const wrappers = context.options[1]?.wrappers ?? {};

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
                const isReceiver = visitLocalValue(node.callee.object, receiver => isVSCodeImport(receiver, namespace) ||
                    (receiver.type === 'MemberExpression' && propertyName(receiver) === namespace &&
                        visitLocalValue(receiver.object, value => isVSCodeImport(value))));
                if (isReceiver) {
                    return propertyName(node.callee);
                }
            }

            const visiting = new Set();

            // Consumers that track definite properties need a match on every possible branch.
            function visitLocalValue(node, visit) {
                node = unwrapTypeExpression(node);
                if (!node) {
                    return false;
                }
                if (node.type === 'Identifier') {
                    const def = definition(node);
                    if (def?.type === 'Variable' && def.parent.kind === 'const' &&
                        def.node.id.type === 'Identifier') {
                        if (visiting.has(def)) {
                            return false;
                        }
                        visiting.add(def);
                        const matched = visitLocalValue(def.node.init, visit);
                        visiting.delete(def);
                        return matched;
                    }
                } else if (node.type === 'ConditionalExpression') {
                    const consequent = visitLocalValue(node.consequent, visit);
                    const alternate = visitLocalValue(node.alternate, visit);
                    return consequent && alternate;
                } else if (node.type === 'LogicalExpression') {
                    const left = node.operator !== '&&' && visitLocalValue(node.left, visit);
                    const right = visitLocalValue(node.right, visit);
                    return left && right;
                }
                return visit(node);
            }

            function report(node, target, text, messageId = 'hardcoded') {
                const key = `${target}: ${text}`;
                const count = remaining.get(key) ?? 0;
                if (count > 0) {
                    remaining.set(key, count - 1);
                } else {
                    context.report({ node, messageId, data: { target, text } });
                }
            }

            // Error text from Node, the CLI or DCP is English and has no context, for example
            // showErrorMessage(error.message). A strings.ts function such as failedToStart(error.message)
            // puts it inside a translated sentence, so a .message nested in a call isn't reported.
            function checkRawError(expression, target) {
                visitLocalValue(expression, node => {
                    if (node.type === 'MemberExpression' && propertyName(node) === 'message') {
                        // A local object literal such as { message: noCsprojFound } isn't error text; check
                        // the value it holds instead. Every branch has to resolve, or the unknown one could
                        // still be an Error.
                        if (!checkMessageProperty(node.object, target)) {
                            report(node, target, source.getText(node), 'rawError');
                        }
                    } else if (node.type === 'TemplateLiteral') {
                        node.expressions.forEach(expression => checkRawError(expression, target));
                    } else if (node.type === 'BinaryExpression' && node.operator === '+') {
                        checkRawError(node.left, target);
                        checkRawError(node.right, target);
                    }
                });
            }

            function checkMessageProperty(expression, target) {
                return visitLocalValue(expression, object => {
                    if (object.type !== 'ObjectExpression') {
                        return false;
                    }
                    // Later properties win. A spread after message, as in { message: text, ...response },
                    // can replace it, so the spread has to resolve to a checked message too, unless it's
                    // a local object that has no message at all, as in { message: text, ...{ code: 1 } }.
                    for (const property of object.properties.toReversed()) {
                        if (property.type === 'SpreadElement') {
                            if (hasNoMessage(property.argument)) {
                                continue;
                            }
                            return checkMessageProperty(property.argument, target);
                        }
                        if (propertyName(property) === 'message') {
                            checkMessage(property.value, target);
                            return true;
                        }
                    }
                    return false;
                });
            }

            // True only when every branch is a local object literal with no message property. A computed
            // key could be 'message', so it counts as one.
            function hasNoMessage(expression) {
                return visitLocalValue(expression, object => object.type === 'ObjectExpression' && object.properties.every(property =>
                    property.type === 'SpreadElement'
                        ? hasNoMessage(property.argument)
                        : !property.computed && propertyName(property) !== 'message'));
            }

            function checkMessage(expression, target) {
                checkText(expression, target);
                checkRawError(expression, target);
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

            function checkFields(expression, fields, target, checkValue = checkText) {
                for (const field of fields) {
                    checkField(expression, field, `${target}.${field}`, checkValue);
                }
            }

            function assignedOption(expression, field) {
                expression = unwrapTypeExpression(expression);
                if (expression?.type !== 'Identifier') {
                    return;
                }
                const def = definition(expression);
                const declaration = def?.parent;
                const block = declaration?.parent;
                if (def?.type !== 'Variable' || declaration.kind !== 'const' || !['BlockStatement', 'Program'].includes(block?.type)) {
                    return;
                }
                let statement = expression;
                while (statement.parent && statement.parent !== block) {
                    if (['ArrowFunctionExpression', 'FunctionExpression', 'FunctionDeclaration'].includes(statement.type)) {
                        return;
                    }
                    statement = statement.parent;
                }
                if (statement.parent !== block) {
                    return;
                }

                // Only track direct, unconditional writes between the declaration and use.
                for (let index = block.body.indexOf(statement) - 1; index > block.body.indexOf(declaration); index--) {
                    const candidate = block.body[index];
                    const assignment = candidate.type === 'ExpressionStatement' ? candidate.expression : undefined;
                    if (assignment?.type === 'AssignmentExpression' && assignment.operator === '=' &&
                        assignment.left.type === 'MemberExpression' && assignment.left.object.type === 'Identifier' &&
                        assignment.left.object.name === expression.name && propertyName(assignment.left) === field) {
                        return assignment.right;
                    }
                }
            }

            function checkField(expression, field, target, checkValue = checkText) {
                const assigned = assignedOption(expression, field);
                if (assigned) {
                    checkValue(assigned, target);
                    return true;
                }
                return visitLocalValue(expression, node => {
                    if (node.type !== 'ObjectExpression') {
                        return false;
                    }
                    // Later properties win, but an unknown spread may leave the earlier value intact.
                    for (const property of node.properties.toReversed()) {
                        if (property.type === 'SpreadElement') {
                            if (checkField(property.argument, field, target, checkValue)) {
                                return true;
                            }
                        } else if (propertyName(property) === field) {
                            checkValue(property.value, target);
                            return true;
                        }
                    }
                    return false;
                });
            }

            function checkCallback(expression, checkValue) {
                visitLocalValue(expression, node => {
                    if (node.type === 'Identifier') {
                        const def = definition(node);
                        if (def?.type === 'FunctionName' && def.node.type === 'FunctionDeclaration') {
                            node = def.node;
                        }
                    }
                    if (!['ArrowFunctionExpression', 'FunctionExpression', 'FunctionDeclaration'].includes(node.type)) {
                        return;
                    }
                    if (node.body.type !== 'BlockStatement') {
                        checkValue(node.body);
                        return;
                    }
                    function visitStatement(statement) {
                        if (statement.type === 'ReturnStatement') {
                            checkValue(statement.argument);
                        } else if (!['ArrowFunctionExpression', 'FunctionExpression', 'FunctionDeclaration',
                            'ClassDeclaration', 'ClassExpression'].includes(statement.type)) {
                            for (const key of source.visitorKeys[statement.type] ?? []) {
                                const child = statement[key];
                                if (Array.isArray(child)) {
                                    child.filter(Boolean).forEach(visitStatement);
                                } else if (child) {
                                    visitStatement(child);
                                }
                            }
                        }
                    }
                    visitStatement(node.body);
                });
            }

            function checkValidation(expression, target) {
                checkText(expression, target);
                checkField(expression, 'message', `${target}.message`);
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
                    } else if (node.type === 'CallExpression' && node.callee.type === 'MemberExpression' &&
                        propertyName(node.callee) === 'map') {
                        checkCallback(node.arguments[0], visit);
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
                    const callee = node.callee.type === 'Identifier' ? node.callee.name
                        : node.callee.type === 'MemberExpression' ? propertyName(node.callee) : undefined;
                    if (callee !== undefined && Object.hasOwn(wrappers, callee)) {
                        for (const path of wrappers[callee]) {
                            const [index, field] = path.split('.');
                            const argument = node.arguments[Number(index)];
                            const target = `${callee} argument ${path}`;
                            if (field === undefined) {
                                checkMessage(argument, target);
                            } else {
                                checkField(argument, field, target, checkMessage);
                            }
                        }
                        return;
                    }
                    const api = vscodeApi(node, 'window');
                    if (notificationApis.has(api)) {
                        checkMessage(node.arguments[0], `${api} message`);
                        function checkAction(arg) {
                            checkText(arg, `${api} action`);
                            checkFields(arg, ['detail', 'title'], `${api} options/action`, checkMessage);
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
                        if (api === 'showInputBox') {
                            checkField(node.arguments[0], 'validateInput', `${api} options.validateInput`, (callback, target) =>
                                checkCallback(callback, value => checkValidation(value, target)));
                        }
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
                        } else if (api === 'createInputBox' && field === 'validationMessage') {
                            checkValidation(node.right, `${api}.${field}`);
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

    for (const [file, text] of Object.entries(sources)) {
        const source = ts.createSourceFile(file, text, ts.ScriptTarget.Latest);
        // strings['yesLabel'] reads a strings.ts export, not a manifest label, so it doesn't count.
        const runtimeNamespaces = new Set(source.statements
            .filter(statement => ts.isImportDeclaration(statement) && ts.isStringLiteral(statement.moduleSpecifier) &&
                /(^|\/)loc\/strings$/.test(statement.moduleSpecifier.text) &&
                statement.importClause?.namedBindings !== undefined && ts.isNamespaceImport(statement.importClause.namedBindings))
            .map(statement => statement.importClause.namedBindings.name.text));
        function visitSource(node) {
            // Code can look up a manifest label directly, for example labels['command.title'].
            if (ts.isElementAccessExpression(node) && ts.isStringLiteralLike(node.argumentExpression) &&
                !(ts.isIdentifier(node.expression) && runtimeNamespaces.has(node.expression.text)) &&
                Object.hasOwn(catalog, node.argumentExpression.text)) {
                used.add(node.argumentExpression.text);
            }
            ts.forEachChild(node, visitSource);
        }
        visitSource(source);
    }

    const allowed = new Set(knownUnused);
    for (const key of Object.keys(catalog).sort()) {
        if (!used.has(key) && !allowed.has(key)) {
            issues.push(`Unused package.nls.json key ${JSON.stringify(key)}.`);
        }
    }
    return issues;
}

function createManifestRule(extensionRoot) {
    return {
        meta: {
            type: 'problem',
            schema: [{ type: 'array', items: { type: 'string' } }],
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
                    for (const issue of findManifestIssues(manifest, catalog, sources, context.options[0] ?? [])) {
                        context.report({ loc: { line: 1, column: 0 }, messageId: 'catalog', data: { issue } });
                    }
                },
            };
        },
    };
}

module.exports = { createPromptRule, createManifestRule, findManifestIssues };
