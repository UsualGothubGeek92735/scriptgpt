namespace ScriptGPT;

public static class ToolSetup
{
    public static ToolRegistry BuildRegistry(string workdir, bool headless)
    {
        var registry = new ToolRegistry();
        foreach (var tool in FileTools.Build(workdir))
            registry.Add(tool);
        foreach (var tool in ShellTools.Build(workdir))
            registry.Add(tool);
        foreach (var tool in SearchTools.Build(workdir))
            registry.Add(tool);
        foreach (var tool in EnvironmentTools.Build(workdir))
            registry.Add(tool);
        foreach (var tool in DiagnosticTools.Build())
            registry.Add(tool);
        foreach (var tool in ScreenTools.Build())
            registry.Add(tool);
        foreach (var tool in SshTools.Build(workdir))
            registry.Add(tool);
        foreach (var tool in WebTools.Build())
            registry.Add(tool);
        foreach (var tool in BrowserTools.Build(new BrowserSession(headless), workdir))
            registry.Add(tool);
        foreach (var tool in SerialTools.Build())
            registry.Add(tool);
        foreach (var tool in MediaTools.Build())
            registry.Add(tool);
        foreach (var tool in GameTools.Build())
            registry.Add(tool);
        foreach (var tool in GitHubTools.Build())
            registry.Add(tool);
        foreach (var tool in Plugins.LoadEnabled())
        {
            if (registry.Get(tool.Name) is not null)
            {
                Console.Error.WriteLine(
                    $"Skipping plugin tool '{tool.Name}': a built-in tool with that name exists.");
                continue;
            }
            registry.Add(tool);
        }
        return registry;
    }
}
