using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using AvantRD.Web.Services;

namespace AvantRD.Web.Pages.DevTools;

// Available only when running in Development (returns 404 on the server).
public class PasswordHashModel(IWebHostEnvironment env) : PageModel
{
    [BindProperty]
    public string? Password { get; set; }

    public string? Result { get; private set; }

    public IActionResult OnGet() => env.IsDevelopment() ? Page() : NotFound();

    public IActionResult OnPost()
    {
        if (!env.IsDevelopment())
            return NotFound();

        if (!string.IsNullOrEmpty(Password))
            Result = PasswordHasher.Hash(Password);

        return Page();
    }
}
