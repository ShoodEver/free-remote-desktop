namespace AvantRD.Web.Services;

public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    // Signed Windows agent, relative to the app folder. Not inside wwwroot,
    // so it can only be downloaded through /agent.
    public string WindowsExePath { get; set; } = "AgentFiles/AvantRD-Support.exe";
}
