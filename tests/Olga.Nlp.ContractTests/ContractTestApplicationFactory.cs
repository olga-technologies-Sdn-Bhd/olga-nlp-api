using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Olga.Nlp.Infrastructure;

namespace Olga.Nlp.ContractTests;

public sealed class ContractTestApplicationFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var databaseName = $"olga-nlp-contract-{Guid.NewGuid():N}";
        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(services =>
            services.AddDbContext<NlpDbContext>(options => options.UseInMemoryDatabase(databaseName)));
    }
}
