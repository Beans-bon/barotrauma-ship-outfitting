namespace PluginToolbox;

internal static class Program
{
    private static string ProjectRoot
    {
        get
        {
            return Path.Combine(Path.GetDirectoryName(typeof(Program).Assembly.Location)!, "..", "..", "..", "..", ".."); // bin/Debug/net8.0 -> repo root (the toolbox is in tools/PluginToolbox)
        }
    }

    internal static void Main(string[] args)
    {
        foreach (string arg in args)
        {
            switch (arg)
            {
                case "--build":
                    Build();
                    return;
            }
        }

        string? action = AskForInput("What to do? [build]");
        if (action == null) { return; }

        switch (action)
        {
            case "build":
                Build();
                break;
        }
    }

    private static void Build()
    {
        string buildPath = Path.Combine(Directory.GetCurrentDirectory(), "Build");
        if (Directory.Exists(buildPath))
        {
            Directory.Delete(buildPath, recursive: true);
        }

        List<(string ProjectPath, Runtime Runtime)> projects = [
            ($@"{ProjectRoot}\build\WindowsClient.csproj", Runtime.Windows),
            ($@"{ProjectRoot}\build\LinuxClient.csproj", Runtime.Linux),
            ($@"{ProjectRoot}\build\MacClient.csproj", Runtime.Mac),
            ($@"{ProjectRoot}\build\WindowsServer.csproj", Runtime.Windows),
            ($@"{ProjectRoot}\build\LinuxServer.csproj", Runtime.Linux),
            ($@"{ProjectRoot}\build\MacServer.csproj", Runtime.Mac)
        ];

        bool buildFailed = false;

        foreach (var project in projects)
        {
            Logger.Log($"Building {project.ProjectPath}");
            if (!DotnetCmd.CompileProject(project.ProjectPath, Configuration.Release, project.Runtime))
            {
                buildFailed = true;
                break;
            }
        }

        if (buildFailed)
        {
            Logger.LogError("One of the projects failed to build, exiting...");
        }
        else
        {
            Logger.Log("Finished building!");
        }
    }

    private static string? AskForInput(string prompt)
    {
        Logger.Log($"{prompt}: ");
        return Console.ReadLine();
    }
}