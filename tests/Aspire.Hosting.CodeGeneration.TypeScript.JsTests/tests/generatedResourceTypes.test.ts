import { describe, it, expect, vi } from 'vitest';
import { fileURLToPath } from 'node:url';
import { AspireClient, Handle, wrapIfHandle } from '@aspire/transport';

// Runs the TypeScript SDK the code generator emits (its verified snapshot) against a mocked
// transport, so the wrappers it returns can be checked at run time rather than as text.
const generatedSdk = fileURLToPath(new URL(
    '../../Aspire.Hosting.CodeGeneration.TypeScript.Tests/Snapshots/TwoPassScanningGeneratedAspire.verified.ts',
    import.meta.url));

const builderType = 'Aspire.Hosting/Aspire.Hosting.IDistributedApplicationBuilder';
const containerType = 'Aspire.Hosting/Aspire.Hosting.ApplicationModel.ContainerResource';

interface Call {
    capabilityId: string;
    args: Record<string, unknown> | undefined;
}

// Mirrors AspireClient.invokeCapability: the response is wrapped by the handle's $type.
function createMockClient(responses: Record<string, unknown>): AspireClient & { calls: Call[] } {
    const calls: Call[] = [];
    const client = Object.create(AspireClient.prototype);
    Object.defineProperty(client, 'calls', { value: calls });
    Object.defineProperty(client, 'connected', { get: () => true });
    Object.defineProperty(client, 'trackPromise', { value: vi.fn() });
    Object.defineProperty(client, 'invokeCapability', {
        value: vi.fn(async (capabilityId: string, args?: Record<string, unknown>) => {
            calls.push({ capabilityId, args });
            return wrapIfHandle(structuredClone(responses[capabilityId]), client);
        }),
    });
    return client;
}

describe('generated SDK resource types', () => {
    it('keeps the type the host gives a resource returned as IResource', async () => {
        await import(/* @vite-ignore */ generatedSdk);
        const container = { $handle: 'container-1', $type: containerType };
        const client = createMockClient({
            'Aspire.Hosting/getBuilderResources': [container],
            'Aspire.Hosting/createResourceBuilder': container,
            'Aspire.Hosting/withEnvironment': container,
        });
        const builder = wrapIfHandle({ $handle: 'builder-1', $type: builderType }, client) as {
            getResources(): Promise<unknown[]>;
            createResourceBuilder(resource: unknown): PromiseLike<unknown>;
        };

        const [resource] = await builder.getResources();
        const resourceBuilder = await builder.createResourceBuilder(resource) as {
            withEnvironment?: (name: string, value: string) => PromiseLike<unknown>;
        };

        expect(typeof resourceBuilder.withEnvironment).toBe('function');
        await resourceBuilder.withEnvironment!('TAGGED_BY_TYPE', 'yes');

        const call = client.calls.at(-1)!;
        expect(call.capabilityId).toBe('Aspire.Hosting/withEnvironment');
        expect((call.args!.builder as Handle).toJSON()).toEqual(container);
    });
});
