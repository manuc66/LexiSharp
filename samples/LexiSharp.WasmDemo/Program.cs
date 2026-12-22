using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using LexiSharp.WasmDemo;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(sp => new HttpClient
{
    BaseAddress = new Uri(builder.HostEnvironment.BaseAddress),
    // The optional demo checkpoint is a ~29 MB download; HttpClient's 100 s default is tight on a
    // slow link. The page's other requests are tiny static files on the same origin.
    Timeout = TimeSpan.FromMinutes(5),
});

await builder.Build().RunAsync();
