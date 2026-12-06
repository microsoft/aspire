#pragma warning disable ASPIREDURABLETASK001 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.

var builder = DistributedApplication.CreateBuilder(args);

var scheduler = builder.AddDurableTaskScheduler("scheduler")
    .RunAsEmulator();

var taskHub = scheduler.AddTaskHub("taskhub");

builder.AddDotnetProject("worker", "../DurableTaskWorkerWithDts.Worker/DurableTaskWorkerWithDts.Worker.csproj")
    .WithReference(taskHub)
    .WaitFor(taskHub);

builder.Build().Run();
