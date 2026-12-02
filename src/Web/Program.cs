using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using AvantRD.Web.Hubs;
using AvantRD.Web.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<AdminOptions>(builder.Configuration.GetSection(AdminOptions.SectionName));
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection(AgentOptions.SectionName));
builder.Services.Configure<IceOptions>(builder.Configuration.GetSection(IceOptions.SectionName));
// Keeps login cookies valid across app restarts (set on the server in appsettings.Production.json).
var keysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(keysPath))
{
    builder.Services.AddDataProtection()
        .SetApplicationName("AvantRD")
        .PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}

builder.Services.AddSingleton<SessionCodeService>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<CodeEntryThrottle>();

builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Login";
        options.LogoutPath = "/Logout";
        options.AccessDeniedPath = "/Login";
        options.Cookie.Name = "AvantRD.Admin";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromHours(12);
        options.SlidingExpiration = true;
    });

builder.Services.AddAuthorization();

builder.Services.AddRazorPages(options =>
{
    options.Conventions.AuthorizeFolder("/Admin");
});

// WebRTC setup messages (SDP) can be a few KB; allow up to 64 KB.
builder.Services.AddSignalR(options => options.MaximumReceiveMessageSize = 64 * 1024);

// nginx (on the same server) forwards the real client IP and https scheme.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
});

var app = builder.Build();

app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets();
app.MapRazorPages().WithStaticAssets();
app.MapHub<SupportHub>(SupportHub.Path);

// Agent download. Same signed file for everyone - the user types the code in the agent.
app.MapGet("/agent", (IOptions<AgentOptions> agent, IWebHostEnvironment env) =>
{
    var path = Path.Combine(env.ContentRootPath, agent.Value.WindowsExePath);
    if (!File.Exists(path))
        return Results.NotFound();

    return Results.File(path, "application/octet-stream", "AvantRD-Support.exe");
});

app.Run();
