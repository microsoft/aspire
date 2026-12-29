// base.mts - Core Aspire types: base classes, ReferenceExpression
import { Handle, AspireClient, MarshalledHandle, CancellationToken, registerCancellation, registerHandleWrapper, unregisterCancellation } from './transport.mjs';
import type { AspireClientRpc } from './transport.mjs';

// Re-export transport types for convenience
export { Handle, AspireClient, CapabilityError, CancellationToken, invokeRegisteredCallback, registerCallback, unregisterCallback, registerCancellation, unregisterCancellation } from './transport.mjs';
export type { MarshalledHandle, AtsError, AtsErrorDetails, CallbackFunction } from './transport.mjs';
export { AtsErrorCodes, isMarshalledHandle, isAtsError, wrapIfHandle } from './transport.mjs';

/**
 * Utility type for parameters that accept either a resolved value or a promise of that value.
 * Used by generated APIs to allow passing un-awaited resource builders directly.
 */
export type Awaitable<T> = T | PromiseLike<T>;

// ============================================================================
// Reference Expression
// ============================================================================

/**
 * Represents a reference expression that can be passed to capabilities.
 *
 * Reference expressions are serialized in the protocol as:
 * ```json
 * {
 *   "$expr": {
 *     "format": "redis://{0}:{1}",
 *     "valueProviders": [
 *       { "$handle": "Aspire.Hosting.ApplicationModel/EndpointReference:1" },
 *       { "$handle": "Aspire.Hosting.ApplicationModel/EndpointReference:2" }
 *     ]
 *   }
 * }
 * ```
 *
 * @example
 * ```typescript
 * const redis = await builder.addRedis("cache");
 * const endpoint = await redis.getEndpoint("tcp");
 *
 * // Create a reference expression
 * const expr = refExpr`redis://${endpoint}:6379`;
 *
 * // Use it in an environment variable
 * await api.withEnvironment("REDIS_URL", expr);
 * ```
 */
const referenceExpressionState = new WeakMap<ReferenceExpression, {
    format?: string;
    valueProviders?: unknown[];
    condition?: unknown;
    whenTrue?: ReferenceExpression;
    whenFalse?: ReferenceExpression;
    matchValue?: string;
    handle?: Handle;
    client?: AspireClientRpc;
}>();

export class ReferenceExpression {
    constructor(format: string, valueProviders: unknown[]);
    constructor(handle: Handle, client: AspireClientRpc);
    constructor(condition: unknown, matchValue: string, whenTrue: ReferenceExpression, whenFalse: ReferenceExpression);
    constructor(
        handleOrFormatOrCondition: Handle | string | unknown,
        clientOrValueProvidersOrMatchValue: AspireClientRpc | unknown[] | string,
        whenTrueOrWhenFalse?: ReferenceExpression,
        whenFalse?: ReferenceExpression
    ) {
        const state: {
            format?: string;
            valueProviders?: unknown[];
            condition?: unknown;
            whenTrue?: ReferenceExpression;
            whenFalse?: ReferenceExpression;
            matchValue?: string;
            handle?: Handle;
            client?: AspireClientRpc;
        } = {};

        if (typeof handleOrFormatOrCondition === 'string') {
            state.format = handleOrFormatOrCondition;
            state.valueProviders = clientOrValueProvidersOrMatchValue as unknown[];
        } else if (isHandleLike(handleOrFormatOrCondition)) {
            state.handle = handleOrFormatOrCondition;
            state.client = clientOrValueProvidersOrMatchValue as AspireClientRpc;
        } else {
            state.condition = handleOrFormatOrCondition;
            state.matchValue = (clientOrValueProvidersOrMatchValue as string) ?? 'True';
            state.whenTrue = whenTrueOrWhenFalse;
            state.whenFalse = whenFalse;
        }

        referenceExpressionState.set(this, state);
    }

    /**
     * Gets whether this reference expression is conditional.
     */
    get isConditional(): boolean {
        return referenceExpressionState.get(this)?.condition !== undefined;
    }

    /**
     * Creates a reference expression from a tagged template literal.
     *
     * @param strings - The template literal string parts
     * @param values - The interpolated values (handles to value providers)
     * @returns A ReferenceExpression instance
     */
    /**
     * Serializes the reference expression for JSON-RPC transport.
     * In expression mode, uses the $expr format with format + valueProviders.
     * In conditional mode, uses the $expr format with condition + whenTrue + whenFalse.
     * In handle mode, delegates to the handle's serialization.
     */
    toJSON(): { $expr: { format: string; valueProviders?: unknown[] } | { condition: unknown; whenTrue: unknown; whenFalse: unknown; matchValue: string } } | MarshalledHandle {
        const state = referenceExpressionState.get(this)!;

        if (state.handle) {
            return state.handle.toJSON();
        }

        if (this.isConditional) {
            return {
                $expr: {
                    condition: extractHandleForExpr(state.condition),
                    whenTrue: state.whenTrue!.toJSON(),
                    whenFalse: state.whenFalse!.toJSON(),
                    matchValue: state.matchValue!
                }
            };
        }

        return {
            $expr: {
                format: state.format!,
                valueProviders: state.valueProviders && state.valueProviders.length > 0 ? state.valueProviders : undefined
            }
        };
    }

    /**
     * Resolves the expression to its string value on the server.
     * Only available on server-returned ReferenceExpression instances (handle mode).
     *
     * @param cancellationToken - Optional AbortSignal or CancellationToken for cancellation support
     * @returns The resolved string value, or null if the expression resolves to null
     */
    async getValue(cancellationToken?: AbortSignal | CancellationToken): Promise<string | null> {
        const state = referenceExpressionState.get(this)!;

        if (!state.handle || !state.client) {
            throw new Error('getValue is only available on server-returned ReferenceExpression instances');
        }
        const cancellationTokenId = registerCancellation(state.client, cancellationToken);
        try {
            const rpcArgs: Record<string, unknown> = { context: state.handle };
            if (cancellationTokenId !== undefined) rpcArgs.cancellationToken = cancellationTokenId;
            return await state.client.invokeCapability<string | null>(
                'Aspire.Hosting.ApplicationModel/getValue',
                rpcArgs
            );
        } finally {
            unregisterCancellation(cancellationTokenId);
        }
    }

    /**
     * String representation for debugging.
     */
    toString(): string {
        const state = referenceExpressionState.get(this)!;

        if (state.handle) {
            return `ReferenceExpression(handle)`;
        }
        if (this.isConditional) {
            return `ReferenceExpression(conditional)`;
        }
        return `ReferenceExpression(${state.format})`;
    }

    static create(strings: TemplateStringsArray, ...values: unknown[]): ReferenceExpression {
        return createReferenceExpression(strings, ...values);
    }

    static createConditional(
        condition: unknown,
        whenTrue: ReferenceExpression,
        whenFalse: ReferenceExpression
    ): ReferenceExpression;
    static createConditional(
        condition: unknown,
        matchValue: string,
        whenTrue: ReferenceExpression,
        whenFalse: ReferenceExpression
    ): ReferenceExpression;
    static createConditional(
        condition: unknown,
        matchValueOrWhenTrue: string | ReferenceExpression,
        whenTrueOrWhenFalse: ReferenceExpression,
        whenFalse?: ReferenceExpression
    ): ReferenceExpression {
        if (typeof matchValueOrWhenTrue === 'string') {
            return createConditionalReferenceExpression(condition, matchValueOrWhenTrue, whenTrueOrWhenFalse, whenFalse!);
        }

        return createConditionalReferenceExpression(condition, matchValueOrWhenTrue, whenTrueOrWhenFalse);
    }
}

/**
 * Doubles single braces, because the host reads the text as a .NET format string.
 * Braces that are already doubled stay as they are, so both `{hub}` and `{{hub}}` become `{{hub}}`.
 * The `}}` that ends nested JSON such as `{"a":{"b":1}}` closes two single braces, so each one is doubled.
 *
 * @param text - One literal part of the template
 * @param openBraces - The braces still open from earlier parts, `true` for a doubled one. Updated by this function.
 */
function escapeBraces(text: string, openBraces: boolean[]): string {
    let result = '';
    for (let i = 0; i < text.length; i++) {
        const char = text[i];
        if (char !== '{' && char !== '}') {
            result += char;
            continue;
        }

        let isDoubled = text[i + 1] === char;
        if (char === '{') {
            openBraces.push(isDoubled);
        } else if (openBraces.pop() === false) {
            isDoubled = false;
        }

        if (isDoubled) {
            i++;
        }
        result += char + char;
    }
    return result;
}

function createReferenceExpression(strings: TemplateStringsArray, ...values: unknown[]): ReferenceExpression {
    let format = '';
    const openBraces: boolean[] = [];
    for (let i = 0; i < strings.length; i++) {
        format += escapeBraces(strings[i], openBraces);
        if (i < values.length) {
            format += `{${i}}`;
        }
    }

    const valueProviders = values.map(extractHandleForExpr);

    return new ReferenceExpression(format, valueProviders);
}

function createConditionalReferenceExpression(
    condition: unknown,
    whenTrue: ReferenceExpression,
    whenFalse: ReferenceExpression
): ReferenceExpression;
function createConditionalReferenceExpression(
    condition: unknown,
    matchValue: string,
    whenTrue: ReferenceExpression,
    whenFalse: ReferenceExpression
): ReferenceExpression;
function createConditionalReferenceExpression(
    condition: unknown,
    matchValueOrWhenTrue: string | ReferenceExpression,
    whenTrueOrWhenFalse: ReferenceExpression,
    whenFalse?: ReferenceExpression
): ReferenceExpression {
    if (typeof matchValueOrWhenTrue === 'string') {
        return new ReferenceExpression(condition, matchValueOrWhenTrue, whenTrueOrWhenFalse, whenFalse!);
    }

    return new ReferenceExpression(condition, 'True', matchValueOrWhenTrue, whenTrueOrWhenFalse);
}

registerHandleWrapper('Aspire.Hosting/Aspire.Hosting.ApplicationModel.ReferenceExpression', (handle, client) =>
    new ReferenceExpression(handle, client)
);

/**
 * Extracts a value for use in reference expressions.
 * Supports handles (objects) and string literals.
 * @internal
 */
function extractHandleForExpr(value: unknown): unknown {
    if (value === null || value === undefined) {
        throw new Error('Cannot use null or undefined in reference expression');
    }

    // String literals - include directly in the expression
    if (typeof value === 'string') {
        return value;
    }

    // Number literals - convert to string
    if (typeof value === 'number') {
        return String(value);
    }

    // Handle objects - get their JSON representation
    if (isHandleLike(value)) {
        return value.toJSON();
    }

    // Objects with marshalled expression/handle payloads
    if (typeof value === 'object' && value !== null && ('$handle' in value || '$expr' in value)) {
        return value;
    }

    // Objects with toJSON that returns a marshalled expression or handle
    if (typeof value === 'object' && value !== null && 'toJSON' in value && typeof value.toJSON === 'function') {
        const json = value.toJSON();
        if (json && typeof json === 'object' && ('$handle' in json || '$expr' in json)) {
            return json;
        }
    }

    throw new Error(
        `Cannot use value of type ${typeof value} in reference expression. ` +
        `Expected a Handle, string, or number.`
    );
}

function isHandleLike(value: unknown): value is Handle {
    return (
        value !== null &&
        typeof value === 'object' &&
        '$handle' in value &&
        typeof (value as { $handle?: unknown }).$handle === 'string' &&
        '$type' in value &&
        typeof (value as { $type?: unknown }).$type === 'string' &&
        'toJSON' in value &&
        typeof (value as { toJSON?: unknown }).toJSON === 'function'
    );
}

/**
 * Tagged template function for creating reference expressions.
 *
 * Use this to create dynamic expressions that reference endpoints, parameters, and other
 * value providers. The expression is evaluated at runtime by Aspire.
 *
 * @example
 * ```typescript
 * const redis = await builder.addRedis("cache");
 * const endpoint = await redis.getEndpoint("tcp");
 *
 * // Create a reference expression using the tagged template
 * const expr = refExpr`redis://${endpoint}:6379`;
 *
 * // Use it in an environment variable
 * await api.withEnvironment("REDIS_URL", expr);
 * ```
 */
export function refExpr(strings: TemplateStringsArray, ...values: unknown[]): ReferenceExpression {
    return ReferenceExpression.create(strings, ...values);
}

// ============================================================================
// Interaction Inputs
// ============================================================================

const interactionInputCollectionTypeId = 'Aspire.Hosting/Aspire.Hosting.InteractionInputCollection';

/**
 * Specifies the type of input for an interaction.
 */
export enum InputType {
    Text = 'Text',
    SecretText = 'SecretText',
    Choice = 'Choice',
    Boolean = 'Boolean',
    Number = 'Number'
}

export interface InteractionInputOption {
    key?: string;
    value?: string;
}

export interface InteractionInputFile {
    id?: string;
    name?: string;
    filePath?: string;
}

export interface InteractionInput {
    name?: string;
    label?: string;
    description?: string;
    enableDescriptionMarkdown?: boolean;
    inputType?: InputType;
    required?: boolean;
    options?: InteractionInputOption[];
    value?: string;
    placeholder?: string;
    allowCustomChoice?: boolean;
    disabled?: boolean;
    maxLength?: number;
    files?: InteractionInputFile[];
}

type InteractionInputCollectionHandle = Handle<typeof interactionInputCollectionTypeId>;

const interactionInputCollectionState = new WeakMap<InteractionInputCollection, {
    handle: InteractionInputCollectionHandle;
    client: AspireClientRpc;
    inputsPromise?: Promise<InteractionInput[]>;
}>();

/**
 * Provides access to interaction inputs by name.
 */
export class InteractionInputCollection {
    constructor(handle: InteractionInputCollectionHandle, client: AspireClientRpc) {
        interactionInputCollectionState.set(this, { handle, client });
    }

    toJSON(): MarshalledHandle {
        return getInteractionInputCollectionState(this).handle.toJSON();
    }

    toTransportValue(): MarshalledHandle {
        return this.toJSON();
    }

    async toArray(): Promise<InteractionInput[]> {
        const inputs = await getInteractionInputs(this);
        return [...inputs];
    }

    async get(name: string): Promise<InteractionInput | undefined> {
        const normalizedName = normalizeInteractionInputName(name);
        const inputs = await getInteractionInputs(this);

        return inputs.find(input => normalizeInteractionInputName(input.name) === normalizedName);
    }

    async required(name: string): Promise<InteractionInput> {
        const input = await this.get(name);

        if (!input) {
            throw new Error(`No input with name '${name}' was found.`);
        }

        return input;
    }

    async value(name: string): Promise<string | undefined> {
        return (await this.get(name))?.value;
    }

    async requiredValue(name: string): Promise<string> {
        const value = (await this.required(name)).value;

        if (value === undefined || value === null) {
            throw new Error(`Input '${name}' does not have a value.`);
        }

        return value;
    }
}

function normalizeInteractionInputName(name: string | undefined): string | undefined {
    return name?.toLowerCase();
}

function getInteractionInputCollectionState(collection: InteractionInputCollection) {
    const state = interactionInputCollectionState.get(collection);

    if (!state) {
        throw new Error('InteractionInputCollection was not initialized correctly.');
    }

    return state;
}

async function getInteractionInputs(collection: InteractionInputCollection): Promise<InteractionInput[]> {
    const state = getInteractionInputCollectionState(collection);
    state.inputsPromise ??= state.client.invokeCapability<InteractionInput[]>(
        'Aspire.Hosting/InteractionInputCollection.toArray',
        { context: state.handle }
    );

    return state.inputsPromise;
}

registerHandleWrapper(interactionInputCollectionTypeId, (handle, client) =>
    new InteractionInputCollection(handle as InteractionInputCollectionHandle, client)
);

/**
 * Thenable wrapper for {@link InteractionInputCollection} that enables fluent by-name access.
 *
 * Collection-returning getters (for example `result.inputs()`, `validationContext.inputs()`, and a
 * command's `arguments()`) return this instead of a bare `Promise<InteractionInputCollection>`. It
 * is awaitable — `await x.inputs()` still resolves to the {@link InteractionInputCollection} — but
 * it also forwards the by-name accessors, so callers can chain `await result.inputs().value("color")`
 * without an intermediate await. The C#, Go, Java, and Python surfaces already chain this way; this
 * restores the same ergonomics for TypeScript, where the underlying accessor is an async RPC.
 */
export interface InteractionInputCollectionPromise extends PromiseLike<InteractionInputCollection> {
    /** Returns a snapshot copy of all inputs in the collection. */
    toArray(): Promise<InteractionInput[]>;
    /** Gets the input with the specified name, or `undefined` if no such input exists. */
    get(name: string): Promise<InteractionInput | undefined>;
    /** Gets the input with the specified name, throwing if no such input exists. */
    required(name: string): Promise<InteractionInput>;
    /** Gets the value of the input with the specified name, or `undefined` if absent. */
    value(name: string): Promise<string | undefined>;
    /** Gets the value of the input with the specified name, throwing if absent or unset. */
    requiredValue(name: string): Promise<string>;
}

export class InteractionInputCollectionPromiseImpl implements InteractionInputCollectionPromise {
    constructor(private _promise: Promise<InteractionInputCollection>, private _client: AspireClientRpc, track = true) {
        if (track) { _client.trackPromise(_promise); }
    }

    then<TResult1 = InteractionInputCollection, TResult2 = never>(
        onfulfilled?: ((value: InteractionInputCollection) => TResult1 | PromiseLike<TResult1>) | null,
        onrejected?: ((reason: unknown) => TResult2 | PromiseLike<TResult2>) | null
    ): PromiseLike<TResult1 | TResult2> {
        return this._promise.then(onfulfilled, onrejected);
    }

    toArray(): Promise<InteractionInput[]> {
        return this._promise.then(c => c.toArray());
    }

    get(name: string): Promise<InteractionInput | undefined> {
        return this._promise.then(c => c.get(name));
    }

    required(name: string): Promise<InteractionInput> {
        return this._promise.then(c => c.required(name));
    }

    value(name: string): Promise<string | undefined> {
        return this._promise.then(c => c.value(name));
    }

    requiredValue(name: string): Promise<string> {
        return this._promise.then(c => c.requiredValue(name));
    }
}

// ============================================================================
// ResourceBuilderBase
// ============================================================================

export interface HandleReference {
    toJSON(): MarshalledHandle;
}

/**
 * Base class for resource builders (e.g., RedisBuilder, ContainerBuilder).
 * Provides handle management and JSON serialization.
 */
export class ResourceBuilderBase<THandle extends Handle = Handle> implements HandleReference {
    constructor(protected _handle: THandle, protected _client: AspireClientRpc) {}

    toJSON(): MarshalledHandle { return this._handle.toJSON(); }
}

// ============================================================================
// FluentPromise<T> - Generated fluent promise implementation
// ============================================================================

/** @internal */
export type FluentPromiseConstructor = new (
    promise: Promise<any>,
    client: AspireClientRpc,
    track?: boolean
) => PromiseLike<any>;

/** @internal */
export type FluentPromiseConstructorProvider = () => FluentPromiseConstructor;

/** @internal */
export type FluentPromiseTransition =
    | null
    | FluentPromiseConstructorProvider
    | readonly [
        FluentPromiseConstructorProvider,
        track: boolean,
        trackTransitions?: boolean
    ];

/** @internal */
export type FluentPromiseTransitions = Readonly<Record<string, FluentPromiseTransition>>;

/**
 * Shared implementation for generated thenable wrappers.
 *
 * Generated promise interfaces retain their full typed method surface. At runtime, missing
 * methods are forwarded through the resolved object and only results that support further
 * fluent chaining are rewrapped according to the generated transition table.
 *
 * @internal
 */
export class FluentPromise<T> implements PromiseLike<T> {
    constructor(
        private readonly _promise: Promise<T>,
        private readonly _client: AspireClientRpc,
        track = true,
        private readonly _trackTransitions = true
    ) {
        if (track) {
            _client.trackPromise(_promise);
        }

        return new Proxy(this, {
            has: (target, property) =>
                Reflect.has(target, property) ||
                (typeof property === 'string' &&
                    Object.prototype.hasOwnProperty.call(target.transitions, property)),
            get: (target, property, receiver) => {
                const isForwardedMember = typeof property === 'string' &&
                    Object.prototype.hasOwnProperty.call(target.transitions, property);
                if (!isForwardedMember) {
                    if (Reflect.has(target, property)) {
                        const value = Reflect.get(target, property, receiver);
                        return typeof value === 'function' ? value.bind(target) : value;
                    }

                    return undefined;
                }

                if (typeof property !== 'string') {
                    return undefined;
                }

                return (...args: unknown[]) => {
                    const promise = target._promise.then(value => {
                        const member = (value as Record<string, unknown>)[property];
                        if (typeof member !== 'function') {
                            throw new Error(`Fluent promise target does not define method '${property}'.`);
                        }

                        return Reflect.apply(member, value, args);
                    });

                    const transition = target.transitions[property];
                    if (transition === undefined || transition === null) {
                        return promise;
                    }

                    const [getConstructor, shouldTrack, shouldTrackTransitions = true] = Array.isArray(transition)
                        ? transition
                        : [transition, true, true] as const;
                    const PromiseConstructor = getConstructor();
                    return new PromiseConstructor(
                        promise,
                        target._client,
                        target._trackTransitions && shouldTrack,
                        target._trackTransitions && shouldTrackTransitions);
                };
            }
        });
    }

    protected get transitions(): FluentPromiseTransitions {
        return {};
    }

    then<TResult1 = T, TResult2 = never>(
        onfulfilled?: ((value: T) => TResult1 | PromiseLike<TResult1>) | null,
        onrejected?: ((reason: unknown) => TResult2 | PromiseLike<TResult2>) | null
    ): PromiseLike<TResult1 | TResult2> {
        return this._promise.then(onfulfilled, onrejected);
    }
}

/** @internal */
export type FluentPromiseClass<T, TPromise extends PromiseLike<T>> = new (
    promise: Promise<T>,
    client: AspireClientRpc,
    track?: boolean,
    trackTransitions?: boolean
) => TPromise;

/**
 * Creates a typed generated promise implementation backed by {@link FluentPromise}.
 *
 * The transition factory is lazy because generated types can refer to promise implementations
 * declared later in the module. Its result is cached once the module has initialized.
 *
 * @internal
 */
export function createFluentPromiseClass<T, TPromise extends PromiseLike<T>>(
    createTransitions: () => FluentPromiseTransitions
): FluentPromiseClass<T, TPromise> {
    let transitions: FluentPromiseTransitions | undefined;

    class GeneratedFluentPromise extends FluentPromise<T> {
        protected override get transitions(): FluentPromiseTransitions {
            return transitions ??= createTransitions();
        }
    }

    return GeneratedFluentPromise as unknown as FluentPromiseClass<T, TPromise>;
}

// ============================================================================
// AspireList<T> - Mutable List Wrapper
// ============================================================================

/**
 * Wrapper for a mutable .NET List<T>.
 * Provides array-like methods that invoke capabilities on the underlying collection.
 *
 * @example
 * ```typescript
 * const items = await resource.getItems(); // Returns AspireList<ItemBuilder>
 * const count = await items.count();
 * const first = await items.get(0);
 * await items.add(newItem);
 * ```
 */
export type AspireList<T> = {
    count(): Promise<number>;
    get(index: number): Promise<T>;
    add(item: T): Promise<void>;
    removeAt(index: number): Promise<void>;
    clear(): Promise<void>;
    toArray(): Promise<T[]>;
    toTransportValue(): Promise<MarshalledHandle>;
    toJSON(): MarshalledHandle;
};

class AspireListImpl<T> implements AspireList<T> {
    private _resolvedHandle?: Handle;
    private _resolvePromise?: Promise<Handle>;

    constructor(
        private readonly _handleOrContext: Handle,
        private readonly _client: AspireClientRpc,
        private readonly _typeId: string,
        private readonly _getterCapabilityId?: string
    ) {
        // If no getter capability, the handle is already the list handle
        if (!_getterCapabilityId) {
            this._resolvedHandle = _handleOrContext;
        }
    }

    /**
     * Ensures we have the actual list handle by calling the getter if needed.
     */
    private async _ensureHandle(): Promise<Handle> {
        if (this._resolvedHandle) {
            return this._resolvedHandle;
        }
        if (this._resolvePromise) {
            return this._resolvePromise;
        }
        // Call the getter capability to get the actual list handle
        this._resolvePromise = (async () => {
            const result = await this._client.invokeCapability(this._getterCapabilityId!, {
                context: this._handleOrContext
            });
            this._resolvedHandle = result as Handle;
            return this._resolvedHandle;
        })();
        return this._resolvePromise;
    }

    /**
     * Gets the number of elements in the list.
     */
    async count(): Promise<number> {
        const handle = await this._ensureHandle();
        return await this._client.invokeCapability('Aspire.Hosting/List.length', {
            list: handle
        }) as number;
    }

    /**
     * Gets the element at the specified index.
     */
    async get(index: number): Promise<T> {
        const handle = await this._ensureHandle();
        return await this._client.invokeCapability('Aspire.Hosting/List.get', {
            list: handle,
            index
        }) as T;
    }

    /**
     * Adds an element to the end of the list.
     */
    async add(item: T): Promise<void> {
        const handle = await this._ensureHandle();
        await this._client.invokeCapability('Aspire.Hosting/List.add', {
            list: handle,
            item
        });
    }

    /**
     * Removes the element at the specified index.
     */
    async removeAt(index: number): Promise<void> {
        const handle = await this._ensureHandle();
        await this._client.invokeCapability('Aspire.Hosting/List.removeAt', {
            list: handle,
            index
        });
    }

    /**
     * Clears all elements from the list.
     */
    async clear(): Promise<void> {
        const handle = await this._ensureHandle();
        await this._client.invokeCapability('Aspire.Hosting/List.clear', {
            list: handle
        });
    }

    /**
     * Converts the list to an array (creates a copy).
     */
    async toArray(): Promise<T[]> {
        const handle = await this._ensureHandle();
        return await this._client.invokeCapability('Aspire.Hosting/List.toArray', {
            list: handle
        }) as T[];
    }

    async toTransportValue(): Promise<MarshalledHandle> {
        const handle = await this._ensureHandle();
        return handle.toJSON();
    }

    toJSON(): MarshalledHandle {
        if (!this._resolvedHandle) {
            throw new Error(
                'AspireList must be resolved before it can be serialized directly. ' +
                'Pass it to generated SDK methods instead of calling JSON.stringify directly.'
            );
        }

        return this._resolvedHandle.toJSON();
    }
}

export const AspireList = AspireListImpl;

// ============================================================================
// AspireDict<K, V> - Mutable Dictionary Wrapper
// ============================================================================

/**
 * Wrapper for a mutable .NET Dictionary<K, V>.
 * Provides object-like methods that invoke capabilities on the underlying collection.
 *
 * @example
 * ```typescript
 * const config = await resource.getConfig(); // Returns AspireDict<string, string>
 * const value = await config.get("key");
 * await config.set("key", "value");
 * const hasKey = await config.containsKey("key");
 * ```
 */
export type AspireDict<K, V> = {
    count(): Promise<number>;
    get(key: K): Promise<V>;
    set(key: K, value: V): Promise<void>;
    containsKey(key: K): Promise<boolean>;
    remove(key: K): Promise<boolean>;
    clear(): Promise<void>;
    keys(): Promise<K[]>;
    values(): Promise<V[]>;
    toObject(): Promise<Record<string, V>>;
    toTransportValue(): Promise<MarshalledHandle>;
    toJSON(): MarshalledHandle;
};

class AspireDictImpl<K, V> implements AspireDict<K, V> {
    private _resolvedHandle?: Handle;
    private _resolvePromise?: Promise<Handle>;

    constructor(
        private readonly _handleOrContext: Handle,
        private readonly _client: AspireClientRpc,
        private readonly _typeId: string,
        private readonly _getterCapabilityId?: string
    ) {
        // If no getter capability, the handle is already the dictionary handle
        if (!_getterCapabilityId) {
            this._resolvedHandle = _handleOrContext;
        }
    }

    /**
     * Ensures we have the actual dictionary handle by calling the getter if needed.
     */
    private async _ensureHandle(): Promise<Handle> {
        if (this._resolvedHandle) {
            return this._resolvedHandle;
        }
        if (this._resolvePromise) {
            return this._resolvePromise;
        }
        // Call the getter capability to get the actual dictionary handle
        this._resolvePromise = (async () => {
            const result = await this._client.invokeCapability(this._getterCapabilityId!, {
                context: this._handleOrContext
            });
            this._resolvedHandle = result as Handle;
            return this._resolvedHandle;
        })();
        return this._resolvePromise;
    }

    /**
     * Gets the number of key-value pairs in the dictionary.
     */
    async count(): Promise<number> {
        const handle = await this._ensureHandle();
        return await this._client.invokeCapability('Aspire.Hosting/Dict.count', {
            dict: handle
        }) as number;
    }

    /**
     * Gets the value associated with the specified key.
     * @throws If the key is not found.
     */
    async get(key: K): Promise<V> {
        const handle = await this._ensureHandle();
        return await this._client.invokeCapability('Aspire.Hosting/Dict.get', {
            dict: handle,
            key
        }) as V;
    }

    /**
     * Sets the value for the specified key.
     */
    async set(key: K, value: V): Promise<void> {
        const handle = await this._ensureHandle();
        await this._client.invokeCapability('Aspire.Hosting/Dict.set', {
            dict: handle,
            key,
            value
        });
    }

    /**
     * Determines whether the dictionary contains the specified key.
     */
    async containsKey(key: K): Promise<boolean> {
        const handle = await this._ensureHandle();
        return await this._client.invokeCapability('Aspire.Hosting/Dict.has', {
            dict: handle,
            key
        }) as boolean;
    }

    /**
     * Removes the value with the specified key.
     * @returns True if the element was removed; false if the key was not found.
     */
    async remove(key: K): Promise<boolean> {
        const handle = await this._ensureHandle();
        return await this._client.invokeCapability('Aspire.Hosting/Dict.remove', {
            dict: handle,
            key
        }) as boolean;
    }

    /**
     * Clears all key-value pairs from the dictionary.
     */
    async clear(): Promise<void> {
        const handle = await this._ensureHandle();
        await this._client.invokeCapability('Aspire.Hosting/Dict.clear', {
            dict: handle
        });
    }

    /**
     * Gets all keys in the dictionary.
     */
    async keys(): Promise<K[]> {
        const handle = await this._ensureHandle();
        return await this._client.invokeCapability('Aspire.Hosting/Dict.keys', {
            dict: handle
        }) as K[];
    }

    /**
     * Gets all values in the dictionary.
     */
    async values(): Promise<V[]> {
        const handle = await this._ensureHandle();
        return await this._client.invokeCapability('Aspire.Hosting/Dict.values', {
            dict: handle
        }) as V[];
    }

    /**
     * Converts the dictionary to a plain object (creates a copy).
     * Only works when K is string.
     */
    async toObject(): Promise<Record<string, V>> {
        const handle = await this._ensureHandle();
        return await this._client.invokeCapability('Aspire.Hosting/Dict.toObject', {
            dict: handle
        }) as Record<string, V>;
    }

    async toTransportValue(): Promise<MarshalledHandle> {
        const handle = await this._ensureHandle();
        return handle.toJSON();
    }

    toJSON(): MarshalledHandle {
        if (!this._resolvedHandle) {
            throw new Error(
                'AspireDict must be resolved before it can be serialized directly. ' +
                'Pass it to generated SDK methods instead of calling JSON.stringify directly.'
            );
        }

        return this._resolvedHandle.toJSON();
    }
}

export const AspireDict = AspireDictImpl;

// ============================================================================
// AspireExport: TypeScript equivalent of [AspireExport] in C#.
//
// An integration author wraps a plain typed function with AspireExport to
// attach capability metadata, then rolls those wrapped functions up into
// defineIntegration. An integration host runtime (not authored by integration
// authors — framework code) enumerates the wrapped functions and serves them
// over the existing integration host protocol (getCapabilities +
// handleExternalCapability).
//
// The wrapped function is returned unchanged (non-enumerable symbol property
// carries the metadata), so the function stays directly callable as a normal
// import from the consumer side — at the price of a minor type inference loss
// on the returned overload.
// ============================================================================

/**
 * Projection schema for a capability parameter. The shape mirrors the C#
 * AtsParameterInfo used by the .NET ATS scanner, and the types below mirror
 * the rest of the AtsCapabilityInfo graph. Consumers of every language read
 * this shape at codegen time; the cross-language delivery path feeds it over
 * the wire via getCapabilities.
 */
export interface AspireCapabilityProjection {
    id: string;
    method: string;
    description: string;
    capabilityKind?: 'Method' | 'PropertyGetter' | 'PropertySetter' | 'InstanceMethod';
    parameters?: readonly AspireCapabilityParameter[];
    returnType: AspireTypeRef;
    targetTypeId?: string;
    targetType?: AspireTypeRef;
    targetParameterName?: string;
    /** Native provider phase invoked only with resource-scoped server authority. */
    lifecyclePhase?: 'initialize' | 'allocated' | 'ready' | 'retiring';
    returnsBuilder?: boolean;
    owningTypeName?: string;
    expandedTargetTypes?: readonly AspireTypeRef[];
}

export interface AspireCapabilityParameter {
    name: string;
    type?: AspireTypeRef;
    isOptional?: boolean;
    isNullable?: boolean;
    isCallback?: boolean;
    callbackParameters?: readonly AspireCallbackParameter[];
    callbackReturnType?: AspireTypeRef;
}

export interface AspireCallbackParameter {
    name: string;
    type: AspireTypeRef;
}

export interface AspireTypeRef {
    typeId: string;
    category: 'Primitive' | 'Enum' | 'Handle' | 'Dto' | 'Callback' | 'Array' | 'List' | 'Dict' | 'Union' | 'Unknown';
    isInterface?: boolean;
    isNullable?: boolean;
    isReadOnly?: boolean;
    elementType?: AspireTypeRef;
    keyType?: AspireTypeRef;
    valueType?: AspireTypeRef;
    unionTypes?: readonly AspireTypeRef[];
}

/**
 * The symbol key under which AspireExport attaches its metadata. The key is
 * `Symbol.for`-scoped so separate module copies can still find the metadata
 * on the same function object.
 */
export const kAspireExport = Symbol.for('@aspire/AspireExport');

export interface AspireExportMetadata {
    id: string;
    method: string;
    description: string;
    projection?: Omit<AspireCapabilityProjection, 'id' | 'method' | 'description'>;
}

export type AspireExportedFunction<TArgs, TResult> =
    ((args: TArgs) => Promise<TResult>) & {
        readonly [kAspireExport]: AspireExportMetadata;
    };

/**
 * Mark a function as an Aspire-exported capability.
 *
 * The function is the real implementation — a normal typed TypeScript function
 * taking the wrapped parameter bag ({ builder, ...flatArgs }) and returning a
 * Promise of a generated handle type. It stays directly callable; AspireExport
 * only attaches metadata via a non-enumerable symbol property.
 *
 * The TypeScript equivalent of marking a .NET extension method with `[AspireExport]`.
 */
export function AspireExport<TArgs, TResult>(
    metadata: AspireExportMetadata,
    impl: (args: TArgs) => Promise<TResult>
): AspireExportedFunction<TArgs, TResult> {
    Object.defineProperty(impl, kAspireExport, {
        value: metadata,
        enumerable: false,
        writable: false,
        configurable: false,
    });
    return impl as AspireExportedFunction<TArgs, TResult>;
}

/**
 * Read the AspireExport metadata attached to a wrapped function, or undefined
 * if the value is not an AspireExport-wrapped function. Used by the integration
 * host runtime to enumerate a package's capabilities at getCapabilities time.
 */
export function getAspireExport(fn: unknown): AspireExportMetadata | undefined {
    if (typeof fn !== 'function') {
        return undefined;
    }
    const meta = (fn as unknown as { [kAspireExport]?: AspireExportMetadata })[kAspireExport];
    return meta;
}

/**
 * Package-level rollup of the AspireExport-wrapped functions an integration
 * contributes. The integration host runtime enumerates the capabilities array
 * and reports each one's metadata over the `getCapabilities` RPC.
 */
export interface AspireIntegrationDefinition {
    name: string;
    capabilities: readonly AspireExportedFunction<any, any>[];
}

/**
 * Roll up one or more AspireExport-wrapped functions into an integration the
 * host runtime can load. Authoring-time equivalent of a `[assembly: AspireExport]`
 * scan root in C#.
 */
export function defineIntegration<T extends AspireIntegrationDefinition>(integration: T): T {
    return integration;
}
