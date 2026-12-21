package main

import (
	"log"

	"apphost/modules/aspire"
)

func main() {
	builder, err := aspire.CreateBuilder()
	if err != nil {
		log.Fatal(aspire.FormatError(err))
	}

	storage := builder.AddAzureStorage("funcstorage")
	queue := storage.AddQueues("queue")

	// ── 1. AddDotnetAzureFunction and its typed fluent APIs ─────────────────────
	functions := builder.AddDotnetAzureFunction("dotnetfunc", "../MyFunctions/MyFunctions.csproj")
	functions.WithHostStorage(storage)
	functions.WithBuildEnvironment("BUILD_KEY", "build-value")
	functions.WithReplicas(2)
	functions.DisableForwardedHeaders()
	functions.WithEndpointsInEnvironment([]string{"http"})
	functions.WithReference(queue)
	if functions.Err() != nil {
		log.Fatal(aspire.FormatError(functions.Err()))
	}

	// ── 1b. DotnetAzureFunctionOptions select or exclude the launch profile ─────
	profiledFunc := builder.AddDotnetAzureFunction("profiledfunc", "../MyFunctions/MyFunctions.csproj", &aspire.AddDotnetAzureFunctionOptions{
		Options: &aspire.DotnetAzureFunctionOptions{LaunchProfileName: aspire.StringPtr("http")},
	})
	if profiledFunc.Err() != nil {
		log.Fatal(aspire.FormatError(profiledFunc.Err()))
	}
	noProfileFunc := builder.AddDotnetAzureFunction("noprofilefunc", "../MyFunctions/MyFunctions.csproj", &aspire.AddDotnetAzureFunctionOptions{
		Options: &aspire.DotnetAzureFunctionOptions{ExcludeLaunchProfile: aspire.BoolPtr(true)},
	})
	if noProfileFunc.Err() != nil {
		log.Fatal(aspire.FormatError(noProfileFunc.Err()))
	}

	// ── 2. Fluent chaining — shared methods keep the Functions builder type ─────
	chainedDotnetFunc := builder.
		AddDotnetAzureFunction("chaineddotnetfunc", "../ChainedFunctions/ChainedFunctions.csproj").
		WithEnvironment("MY_KEY", "my-value").
		WithReference(queue).
		WithHostStorage(storage).
		WithBuildEnvironment("BUILD_KEY", "build-value")
	if chainedDotnetFunc.Err() != nil {
		log.Fatal(aspire.FormatError(chainedDotnetFunc.Err()))
	}

	// ── 3. Legacy AddAzureFunctionsProject compatibility surface ────────────────
	legacyFuncApp := builder.AddAzureFunctionsProject("legacyfunc", "../OtherFunc/OtherFunc.csproj")
	legacyFuncApp.WithHostStorage(storage)
	if legacyFuncApp.Err() != nil {
		log.Fatal(aspire.FormatError(legacyFuncApp.Err()))
	}

	// ── 4. Legacy fluent chaining — verify return types enable chaining ─────────
	chainedFunc := builder.
		AddAzureFunctionsProject("chained-func", "../OtherFunc/OtherFunc.csproj").
		WithHostStorage(storage).
		WithEnvironment("MY_KEY", "my-value").
		WithHttpEndpoint(&aspire.WithHttpEndpointOptions{Port: aspire.IntPtr(7071)})
	if chainedFunc.Err() != nil {
		log.Fatal(aspire.FormatError(chainedFunc.Err()))
	}

	app, err := builder.Build()
	if err != nil {
		log.Fatal(aspire.FormatError(err))
	}
	if err := app.Run(); err != nil {
		log.Fatal(aspire.FormatError(err))
	}
}
