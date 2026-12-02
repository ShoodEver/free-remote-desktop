using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;
using AvantRD.Web.Services;

namespace AvantRD.Web.Pages;

// Home page for users: download the agent. The code is typed in the agent, not here.
public class IndexModel(IOptions<AgentOptions> agent, IWebHostEnvironment env) : PageModel
{
    public bool AgentAvailable { get; private set; }

    public void OnGet()
    {
        AgentAvailable = System.IO.File.Exists(Path.Combine(env.ContentRootPath, agent.Value.WindowsExePath));
    }
}
