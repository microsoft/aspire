import { createBuilder } from './.aspire/modules/aspire.mjs';

const builder = await createBuilder();
await builder.addDockerComposeEnvironment('compose');

const api = await builder.addJavaScriptApp('api', './api', { runScriptName: 'start' })
    .withHttpEndpoint({ env: 'PORT' })
    .withHttpHealthCheck({ path: '/health' })
    .publishAsNodeServer('server.mjs');

const web = await builder.addNuxtApp('web', './web')
    .withNuxtReference('apiBase', api.getEndpoint('http'))
    .withHttpHealthCheck({ path: '/api/health' })
    .withExternalHttpEndpoints()
    .waitFor(api);

// CI can resolve the web graph with an older cutoff without changing the AppHost's npm config.
const webNpmCutoff = process.env.ASPIRE_VALIDATION_NUXT_WEB_NPM_BEFORE;
if (webNpmCutoff) {
    await web.withNpm({ installArgs: [`--before=${webNpmCutoff}`] });
}

await builder.build().run();
