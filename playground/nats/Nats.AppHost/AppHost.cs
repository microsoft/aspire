var builder = DistributedApplication.CreateBuilder(args);

var nats = builder.AddNats("nats")
    .WithJetStream();

builder.AddDotnetProject("api", "../Nats.ApiService/Program.cs")
    .WithExternalHttpEndpoints()
    .WithReference(nats)
    .WaitFor(nats);

builder.AddDotnetProject("backend", "../Nats.Backend/Program.cs")
    .WithReference(nats)
    .WaitFor(nats);

builder.Build().Run();
