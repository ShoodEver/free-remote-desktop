using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;
using AvantRD.Web.Services;

namespace AvantRD.Web.Pages.Admin;

public class ViewerModel(SessionCodeService sessions, IOptions<IceOptions> ice) : PageModel
{
    public string Code { get; private set; } = "";

    public string IceServersJson { get; private set; } = "[]";

    public IActionResult OnGet(string code)
    {
        var session = sessions.Find(code);
        if (session is null)
            return RedirectToPage("/Admin/Index");

        Code = session.Code;
        IceServersJson = JsonSerializer.Serialize(ice.Value.ToRtcIceServers());
        return Page();
    }
}
