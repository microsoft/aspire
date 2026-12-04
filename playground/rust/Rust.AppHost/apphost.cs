// The playground build imports Aspire.AppHost.Sdk from source.
/*
#:sdk Aspire.AppHost.Sdk
*/
#:property IsAspireHost=true
#:property PublishAot=false
#:property TargetFramework=$(DefaultTargetFramework)
#:property AssemblyName=Rust.AppHost
#:property RootNamespace=Rust.AppHost
#:property UserSecretsId=02bbcc01-7921-4f54-9a52-7a711f3fe1f4
#:property AspirePlaygroundReferences=Aspire.Hosting.AppHost;Aspire.Hosting.Rust

var builder = DistributedApplication.CreateBuilder(args);

builder.AddRustApp("app", "../app")
    .WithOtlpExporter(OtlpProtocol.HttpProtobuf)
    .WithHttpEndpoint(env: "PORT")
    .WithHttpHealthCheck("/health");

builder.Build().Run();
