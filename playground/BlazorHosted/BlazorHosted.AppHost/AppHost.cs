var builder = DistributedApplication.CreateBuilder(args);

var weatherApi = builder.AddDotnetProject("weatherapi", "../BlazorHosted.WeatherApi/Program.cs");

var timeApi = builder.AddDotnetProject("timeapi", "../BlazorHosted.TimeApi/Program.cs");

builder.AddDotnetProject("blazorapp", "../BlazorHosted.Server/BlazorHosted.csproj")
    .ProxyBlazorService(weatherApi)
    .ProxyBlazorService(timeApi)
    .ProxyBlazorTelemetry();

builder.Build().Run();
