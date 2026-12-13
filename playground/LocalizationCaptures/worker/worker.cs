#:property PublishAot=false

// Stays running so the dashboard shows the resource as Running with its Stop, Restart, and
// custom commands enabled.
Console.WriteLine("Localization capture worker started.");
await Task.Delay(Timeout.Infinite);
