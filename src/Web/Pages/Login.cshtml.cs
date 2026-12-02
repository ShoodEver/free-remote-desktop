using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;
using AvantRD.Web.Services;

namespace AvantRD.Web.Pages;

public class LoginModel(IOptionsMonitor<AdminOptions> admin, LoginThrottle throttle) : PageModel
{
    [BindProperty]
    public string? Username { get; set; }

    [BindProperty]
    public string? Password { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public string? Error { get; private set; }

    public IActionResult OnGet()
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToPage("/Admin/Index");

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (throttle.IsLocked(ip))
        {
            Error = "Too many failed attempts. Try again later.";
            return Page();
        }

        var options = admin.CurrentValue;
        if (string.IsNullOrWhiteSpace(options.PasswordHash))
        {
            Error = "Admin password is not set on the server.";
            return Page();
        }

        var userOk = string.Equals((Username ?? "").Trim(), options.Username, StringComparison.Ordinal);
        var passOk = PasswordHasher.Verify(Password ?? "", options.PasswordHash);

        if (!userOk || !passOk)
        {
            throttle.RegisterFailure(ip);
            Error = "Invalid username or password.";
            return Page();
        }

        throttle.Reset(ip);

        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, options.Username), new Claim(ClaimTypes.Role, "Admin")],
            CookieAuthenticationDefaults.AuthenticationScheme);

        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));

        if (!string.IsNullOrEmpty(ReturnUrl) && Url.IsLocalUrl(ReturnUrl))
            return LocalRedirect(ReturnUrl);

        return RedirectToPage("/Admin/Index");
    }
}
