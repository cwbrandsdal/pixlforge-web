// Shared MTN Auth admission client. Source: mtnauth/clients/dotnet/MtnAccess.cs.
// Keep this file identical across independently built services.
#nullable enable
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Mtn.Access;

public enum AccessDecision { Unavailable, Denied, Allowed }

public interface IMtnAccess
{
    // Use the stable WorkOS subject from authenticated server state, never a request field.
    Task<AccessDecision> CheckAsync(string subject, CancellationToken cancellationToken,
        string action = "join", string? organizationId = null);

    // Display only. A registration offer never authorizes a person or creates a membership.
    Task<AccessDecision> RegistrationAsync(CancellationToken cancellationToken) =>
        Task.FromResult(AccessDecision.Unavailable);
}

public static class MtnAccessRegistration
{
    public static IServiceCollection AddMtnAccess(this IServiceCollection services, string product)
    {
        services.AddHttpClient("MtnAccess", client => client.Timeout = TimeSpan.FromSeconds(4))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .RedactLoggedHeaders(new[] { "Authorization" });
        services.AddSingleton<IMtnAccess>(provider =>
        {
            var config = provider.GetRequiredService<IConfiguration>().GetSection("MtnAccess");
            return new MtnAccessClient(provider.GetRequiredService<IHttpClientFactory>(),
                product, config["BaseUrl"], config["ServiceKey"]);
        });
        return services;
    }
}

public sealed class MtnAccessClient(
    IHttpClientFactory clients, string product, string? baseUrl, string? serviceKey) : IMtnAccess
{
    public Task<AccessDecision> CheckAsync(string subject, CancellationToken cancellationToken,
        string action = "join", string? organizationId = null)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return Task.FromResult(AccessDecision.Denied);
        return SendAsync(subject, action, organizationId, cancellationToken);
    }

    public Task<AccessDecision> RegistrationAsync(CancellationToken cancellationToken) =>
        SendAsync("", "registration", null, cancellationToken);

    private async Task<AccessDecision> SendAsync(string subject, string action, string? organizationId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(serviceKey) || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var origin)
            || (origin.Scheme != Uri.UriSchemeHttps && !(origin.Scheme == Uri.UriSchemeHttp && origin.IsLoopback))
            || origin.UserInfo.Length != 0 || origin.PathAndQuery != "/" || origin.Fragment.Length != 0)
            return AccessDecision.Unavailable;

        try
        {
            using var client = clients.CreateClient("MtnAccess");
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/api/access/v1/decision"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", serviceKey);
            request.Content = JsonContent.Create(new { product, subject, action, organizationId });
            using var response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK)
                return AccessDecision.Unavailable;
            var result = await response.Content.ReadFromJsonAsync<Reply>(cancellationToken);
            return result?.Allowed switch
            {
                true => AccessDecision.Allowed,
                false => AccessDecision.Denied,
                _ => AccessDecision.Unavailable
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return AccessDecision.Unavailable;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or FormatException
            or NotSupportedException or System.IO.IOException)
        {
            return AccessDecision.Unavailable;
        }
    }

    private sealed record Reply(bool? Allowed);
}
