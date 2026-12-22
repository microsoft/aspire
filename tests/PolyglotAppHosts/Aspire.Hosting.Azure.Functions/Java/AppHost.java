import aspire.*;

void main() throws Exception {
        // Aspire TypeScript AppHost - Azure Functions validation
        // Exercises every exported member of Aspire.Hosting.Azure.Functions
        var builder = DistributedApplication.CreateBuilder();
        var storage = builder.addAzureStorage("funcstorage");
        var queue = storage.addQueues("queue");

        // ── 1. addDotnetAzureFunction and its typed fluent APIs ─────────────────────
        var functions = builder.addDotnetAzureFunction(
            "dotnetfunc",
            "../MyFunctions/MyFunctions.csproj"
        );
        functions.withHostStorage(storage);
        functions.withBuildEnvironment("BUILD_KEY", "build-value");
        functions.withReplicas(2);
        functions.disableForwardedHeaders();
        functions.withEndpointsInEnvironment(new String[] { "http" });
        functions.withReference(queue);

        // ── 1b. DotnetAzureFunctionOptions select or exclude the launch profile ─────
        var profileOptions = new DotnetAzureFunctionOptions();
        profileOptions.setLaunchProfileName("http");
        builder.addDotnetAzureFunction("profiledfunc", "../MyFunctions/MyFunctions.csproj", profileOptions);
        var noProfileOptions = new DotnetAzureFunctionOptions();
        noProfileOptions.setExcludeLaunchProfile(true);
        builder.addDotnetAzureFunction("noprofilefunc", "../MyFunctions/MyFunctions.csproj", noProfileOptions);

        // ── 2. Fluent chaining - shared methods keep the Functions builder type ─────
        builder.addDotnetAzureFunction("chaineddotnetfunc", "../ChainedFunctions/ChainedFunctions.csproj")
            .withEnvironment("MY_KEY", "my-value")
            .withReference(queue)
            .withHostStorage(storage)
            .withBuildEnvironment("BUILD_KEY", "build-value");

        // ── 3. Legacy addAzureFunctionsProject compatibility surface ────────────────
        var legacyFuncApp = builder.addAzureFunctionsProject(
            "legacyfunc",
            "../OtherFunc/OtherFunc.csproj"
        );
        legacyFuncApp.withHostStorage(storage);

        builder.build().run();
    }
