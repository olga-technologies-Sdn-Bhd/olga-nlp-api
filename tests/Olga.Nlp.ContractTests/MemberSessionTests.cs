using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Olga.Nlp.Application;
namespace Olga.Nlp.ContractTests;

public sealed class MemberSessionTests(ContractTestApplicationFactory factory) : IClassFixture<ContractTestApplicationFactory>
{
    [Theory]
    [InlineData("/v1/intents/a-want")]
    [InlineData("/v1/primary-intents/history")]
    public async Task Member_headers_do_not_authenticate(string path)
    {
        using var client = factory.CreateContractClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Member-Id", "A123");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
    [Fact]
    public async Task A_member_session_cannot_read_internal_evaluations()
    {
        using var app = factory.WithMemberSession();
        using var client = app.CreateContractClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", MemberTestAuthentication.Token);
        using var response = await client.GetAsync("/v1/internal/evaluation-runs/example");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
internal static class MemberTestAuthentication
{
    public static string Token => "olg_" + new string('a', 64);
    public static HttpClient CreateContractClient(this WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
    public static WebApplicationFactory<Program> WithMemberSession(this WebApplicationFactory<Program> factory) =>
        factory.WithWebHostBuilder(builder => builder.UseEnvironment("Testing").ConfigureTestServices(services =>
        {
            services.RemoveAll<IMemberSessionValidator>();
            services.AddSingleton<IMemberSessionValidator>(new TestMemberSessionValidator());
        }));
}
internal sealed class TestMemberSessionValidator : IMemberSessionValidator
{
    public Task<MemberSessionIdentity?> ValidateAsync(string token, CancellationToken ct) =>
        Task.FromResult(token == MemberTestAuthentication.Token ? new MemberSessionIdentity("test-session", "A123") : null);
}
