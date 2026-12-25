var builder = DistributedApplication.CreateBuilder(args);

// Starts automatically: the npm installer runs at AppHost startup, then the app starts.
builder.AddJavaScriptApp("auto-app", "../auto-app", "start")
    .WithNpm()
    .WithHttpEndpoint(env: "PORT");

// Explicit start: the npm installer stays NotStarted until you start explicit-app from the dashboard.
// Starting explicit-app runs the installer once, then the app; restarting the app doesn't reinstall.
builder.AddJavaScriptApp("explicit-app", "../explicit-app", "start")
    .WithNpm()
    .WithHttpEndpoint(env: "PORT")
    .WithExplicitStart();

#if !SKIP_DASHBOARD_REFERENCE
builder.AddDotnetProject(KnownResourceNames.AspireDashboard, "../../../src/Aspire.Dashboard/Aspire.Dashboard.csproj");
#endif

builder.Build().Run();
