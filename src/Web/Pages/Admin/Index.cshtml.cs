using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using AvantRD.Web.Services;

namespace AvantRD.Web.Pages.Admin;

public class IndexModel(SessionCodeService sessions, CodeEntryThrottle codeThrottle, LoginThrottle loginThrottle) : PageModel
{
    [TempData]
    public string? NewCode { get; set; }

    // IPs locked after too many wrong codes / admin passwords (15 min). Shown with an Unblock button.
    public List<BlockedIp> Blocked { get; } = [];

    public sealed record BlockedIp(string Ip, string Kind, string Reason, int MinutesLeft);

    public void OnGet()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (ip, until) in codeThrottle.Locked())
            Blocked.Add(new BlockedIp(ip, "code", "Wrong codes", MinutesLeft(until, now)));
        foreach (var (ip, until) in loginThrottle.Locked())
            Blocked.Add(new BlockedIp(ip, "login", "Wrong admin logins", MinutesLeft(until, now)));
    }

    public IActionResult OnPostUnblock(string ip, string kind)
    {
        if (!string.IsNullOrEmpty(ip))
        {
            if (kind == "login")
                loginThrottle.Reset(ip);
            else
                codeThrottle.Reset(ip);
        }

        return RedirectToPage();
    }

    private static int MinutesLeft(DateTimeOffset until, DateTimeOffset now) =>
        Math.Max(1, (int)Math.Ceiling((until - now).TotalMinutes));

    // JSON list for the live table (loaded by JavaScript).
    public IActionResult OnGetList()
    {
        var now = DateTimeOffset.UtcNow;
        var list = sessions.GetAll().Select(s => new
        {
            code = s.Code,
            formatted = SessionCodeService.Format(s.Code),
            status = s.Status.ToString().ToLowerInvariant(),
            statusText = StatusText(s.Status),
            live = s.IsLive,
            canConnect = s.Status is SessionStatus.Approved or SessionStatus.InSession,
            secondsLeft = s.IsUsable(now) ? Math.Max(0, (int)(s.ExpiresUtc - now).TotalSeconds) : -1
        });

        return new JsonResult(list);
    }

    public IActionResult OnPostCreate()
    {
        NewCode = sessions.Create().Code;
        return RedirectToPage();
    }

    private static string StatusText(SessionStatus status) => status switch
    {
        SessionStatus.Waiting => "Waiting for user",
        SessionStatus.CodeEntered => "User entered code",
        SessionStatus.AgentConnected => "Waiting for approval",
        SessionStatus.Approved => "Approved - ready",
        SessionStatus.Declined => "User declined",
        SessionStatus.InSession => "In session",
        SessionStatus.Ended => "Ended",
        _ => status.ToString()
    };
}
