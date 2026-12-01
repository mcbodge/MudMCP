var builder = DistributedApplication.CreateBuilder(args);

builder.AddDotnetProject("muddocs", "../MudDocs/MudDocs.csproj");

builder.Build().Run();
