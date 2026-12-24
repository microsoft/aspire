import { createBuilder } from './.aspire/modules/aspire.mjs';

const builder = await createBuilder();

// Run the Express API and expose its HTTP endpoint externally.
// Launch through the api package's "start" script (tsx) instead of plain `node`:
// plain Node cannot load .ts entrypoints before v23.6, so the starter would
// fail with ERR_UNKNOWN_FILE_EXTENSION on the documented Node 20.19+/22.13+.
const app = await builder
    .addNodeApp("app", "./api", "src/index.ts")
    .withRunScript("start")
    .withHttpEndpoint({ env: "PORT" })
    .withExternalHttpEndpoints();

// Run the Vite frontend after the API and inject the API URL for local proxying.
const frontend = await builder
    .addViteApp("frontend", "./frontend")
    .withReference(app)
    .waitFor(app);

// Bundle the frontend build output into the API container for publish/deploy.
await app.publishWithContainerFiles(frontend, "./static");

await builder.build().run();
