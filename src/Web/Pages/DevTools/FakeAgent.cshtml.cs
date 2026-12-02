using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;
using AvantRD.Web.Services;

namespace AvantRD.Web.Pages.DevTools;

// Available only when running in Development (returns 404 on the server).
public class FakeAgentModel(IWebHostEnvironment env, IOptions<IceOptions> ice) : PageModel
{
    public string IceServersJson { get; private set; } = "[]";

    public IActionResult OnGet()
    {
        if (!env.IsDevelopment())
            return NotFound();

        IceServersJson = JsonSerializer.Serialize(ice.Value.ToRtcIceServers());
        return Page();
    }
}
