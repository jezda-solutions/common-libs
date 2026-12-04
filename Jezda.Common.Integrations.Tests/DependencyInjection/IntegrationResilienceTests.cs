using System.Net;
using System.Net.Http.Headers;
using Jezda.Common.Integrations.Abstractions.Resilience;
using Jezda.Common.Integrations.AzureDevOps.Extensions;
using Jezda.Common.Integrations.AzureDevOps.Providers;
using Jezda.Common.Integrations.ClickUp.Extensions;
using Jezda.Common.Integrations.ClickUp.Providers;
using Jezda.Common.Integrations.GitHub.Extensions;
using Jezda.Common.Integrations.GitHub.Providers;
using Jezda.Common.Integrations.Monday.Extensions;
using Jezda.Common.Integrations.Monday.Providers;
using Jezda.Common.Integrations.Trello;
using Jezda.Common.Integrations.Trello.Extensions;
using Jezda.Common.Integrations.Trello.Providers;
using Jezda.Common.Integrations.Tests.Helpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Polly.CircuitBreaker;
using Xunit;

namespace Jezda.Common.Integrations.Tests.DependencyInjection;

/// <summary>
/// Runs requests through the real resilience pipeline, which the provider tests bypass.
/// </summary>
public class IntegrationResilienceTests
{
    private const string ClientName = "resilience-test";

    private readonly MockHttpMessageHandler _handler = new();

    private HttpClient CreateClient(TimeProvider? time = null, PipelineKeyScope? scope = null)
    {
        var services = new ServiceCollection();
        if (time is not null)
        {
            services.AddSingleton(time);
        }

        var builder = services.AddHttpClient(ClientName, c => c.BaseAddress = new Uri("https://api.example.test/"))
            .ConfigurePrimaryHttpMessageHandler(() => _handler);

        if (scope is { } keyScope)
        {
            builder.AddIntegrationResilience(IntegrationPipelineKeys.AddressAndAuthorization, keyScope);
        }
        else
        {
            builder.AddIntegrationResilience();
        }

        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient(ClientName);
    }

    [Fact]
    public async Task TooManyRequests_LongRetryAfter_IsNotRetried()
    {
        // A retry would wait out Retry-After past the total timeout and turn the 429 into a timeout.
        _handler.EnqueueResponse(() => TooManyRequests(retryAfterSeconds: 60));
        _handler.EnqueueResponse(HttpStatusCode.OK);

        using var response = await CreateClient().GetAsync("items");

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(60), response.Headers.RetryAfter?.Delta);
        Assert.Single(_handler.SentRequests);
    }

    [Fact]
    public async Task TooManyRequests_WithoutRetryAfter_IsNotRetried()
    {
        _handler.EnqueueResponse(() => TooManyRequests(retryAfterSeconds: null));
        _handler.EnqueueResponse(HttpStatusCode.OK);

        using var response = await CreateClient().GetAsync("items");

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Single(_handler.SentRequests);
    }

    [Fact]
    public async Task TooManyRequests_ShortRetryAfter_IsRetried()
    {
        // A short pause, as Azure DevOps and Jira throttling ask for, is still waited out quietly.
        _handler.EnqueueResponse(() => TooManyRequests(retryAfterSeconds: 1));
        _handler.EnqueueResponse(HttpStatusCode.OK);

        using var response = await CreateClient().GetAsync("items");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _handler.SentRequests.Count);
    }

    private static HttpResponseMessage TooManyRequests(int? retryAfterSeconds)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
        if (retryAfterSeconds is { } seconds)
        {
            response.Headers.Add("Retry-After", seconds.ToString());
        }

        return response;
    }

    [Fact]
    public async Task TooManyRequests_DoNotOpenTheSharedCircuitBreaker()
    {
        // The breaker is shared by every token on the named client, so one token's rate limit must
        // not cut off the others. 100 is the breaker's minimum throughput; all of them fail.
        var client = CreateClient();
        for (var i = 0; i < 120; i++)
        {
            _handler.EnqueueResponse(() => TooManyRequests(retryAfterSeconds: 60));
        }

        _handler.EnqueueResponse(HttpStatusCode.OK);

        for (var i = 0; i < 120; i++)
        {
            using var limited = await client.GetAsync("items");
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        }

        using var response = await client.GetAsync("items");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ServiceUnavailable_IsStillRetried()
    {
        _handler.EnqueueResponse(HttpStatusCode.ServiceUnavailable);
        _handler.EnqueueResponse(HttpStatusCode.OK);

        using var response = await CreateClient().GetAsync("items");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _handler.SentRequests.Count);
    }

    [Fact]
    public async Task ServerErrors_StillOpenTheCircuitBreaker()
    {
        // Each call is tried four times; 25 calls give the breaker's minimum throughput of 100.
        var client = CreateClient();
        _handler.RespondTo("/items", ServiceUnavailable);

        for (var i = 0; i < 25; i++)
        {
            using var failed = await client.GetAsync("items");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        }

        await Assert.ThrowsAsync<BrokenCircuitException>(() => client.GetAsync("items"));
    }

    [Fact]
    public async Task HalfOpenProbe_AnsweredTooManyRequests_KeepsTheBreakerOpen()
    {
        // The probe may carry a rate-limited token: its 429 says nothing about whether the site
        // recovered, so it must not close the breaker while the site is still failing.
        var time = new ShiftedTimeProvider();
        var client = CreateClient(time);
        await OpenOnServerErrorsAsync(client);

        time.Shift = BreakDurationPassed;
        _handler.RespondTo("/items", () => TooManyRequests(retryAfterSeconds: null));
        using var probe = await client.GetAsync("items");
        Assert.Equal(HttpStatusCode.TooManyRequests, probe.StatusCode);

        _handler.RespondTo("/items", HttpStatusCode.OK);
        await Assert.ThrowsAsync<BrokenCircuitException>(() => client.GetAsync("items"));
    }

    [Fact]
    public async Task HalfOpenProbe_AnsweredTooManyRequestsWithShortRetryAfter_ReachesTheCallerAsTheRateLimit()
    {
        // A short Retry-After is normally retried, but the probe's 429 has just reopened the breaker:
        // a retry would meet it and the caller would get BrokenCircuitException instead of the 429.
        var time = new ShiftedTimeProvider();
        var client = CreateClient(time);
        await OpenOnServerErrorsAsync(client);

        time.Shift = BreakDurationPassed;
        _handler.RespondTo("/items", () => TooManyRequests(retryAfterSeconds: 1));
        using var probe = await client.GetAsync("items");

        Assert.Equal(HttpStatusCode.TooManyRequests, probe.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), probe.Headers.RetryAfter?.Delta);
        await Assert.ThrowsAsync<BrokenCircuitException>(() => client.GetAsync("items"));
    }

    [Fact]
    public async Task HalfOpenProbe_AnsweredOk_ClosesTheBreaker_AndRateLimitsStayNeutral()
    {
        var time = new ShiftedTimeProvider();
        var client = CreateClient(time);
        await OpenOnServerErrorsAsync(client);

        time.Shift = BreakDurationPassed;
        _handler.RespondTo("/items", HttpStatusCode.OK);
        using var probe = await client.GetAsync("items");
        Assert.Equal(HttpStatusCode.OK, probe.StatusCode);

        // Closed again, a 429 is back to not counting: more than the minimum throughput of them
        // leaves the breaker closed.
        _handler.RespondTo("/items", () => TooManyRequests(retryAfterSeconds: null));
        for (var i = 0; i < 120; i++)
        {
            using var limited = await client.GetAsync("items");
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        }
    }

    [Fact]
    public async Task HalfOpenProbe_AnsweredTooManyRequests_ThenOk_ClosesTheBreaker()
    {
        var time = new ShiftedTimeProvider();
        var client = CreateClient(time);
        await OpenOnServerErrorsAsync(client);

        time.Shift = BreakDurationPassed;
        _handler.RespondTo("/items", () => TooManyRequests(retryAfterSeconds: null));
        using var limited = await client.GetAsync("items");

        time.Shift = BreakDurationPassed * 2;
        _handler.RespondTo("/items", HttpStatusCode.OK);
        using var probe = await client.GetAsync("items");
        Assert.Equal(HttpStatusCode.OK, probe.StatusCode);

        using var after = await client.GetAsync("items");
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task HalfOpenProbe_OnASharedKey_AnsweredWithATokenRefusal_KeepsTheBreakerOpen(HttpStatusCode refusal)
    {
        // The probe may carry a revoked or under-scoped token; other tokens may still get 5xx.
        var time = new ShiftedTimeProvider();
        var client = CreateClient(time);
        await OpenOnServerErrorsAsync(client);

        time.Shift = BreakDurationPassed;
        _handler.RespondTo("/items", refusal);
        using var probe = await client.GetAsync("items");
        Assert.Equal(refusal, probe.StatusCode);

        _handler.RespondTo("/items", HttpStatusCode.OK);
        await Assert.ThrowsAsync<BrokenCircuitException>(() => client.GetAsync("items"));
    }

    [Fact]
    public async Task TokenRefusals_OutsideTheProbe_DoNotOpenTheSharedBreaker()
    {
        var client = CreateClient();
        _handler.RespondTo("/items", HttpStatusCode.Unauthorized);

        for (var i = 0; i < 120; i++)
        {
            using var refused = await client.GetAsync("items");
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }
    }

    [Fact]
    public async Task HalfOpenProbe_OnAPerTokenKey_AnsweredTooManyRequests_ClosesTheBreaker()
    {
        // The probe carries the key's own token: a 429 shows the provider is up, and the caller should
        // get the rate limit with its retry time, not BrokenCircuitException until the window ends.
        var time = new ShiftedTimeProvider();
        var client = CreateClient(time, PipelineKeyScope.PerToken);
        await OpenOnServerErrorsAsync(client);

        time.Shift = BreakDurationPassed;
        _handler.RespondTo("/items", () => TooManyRequests(retryAfterSeconds: null));
        using var probe = await client.GetAsync("items");
        Assert.Equal(HttpStatusCode.TooManyRequests, probe.StatusCode);

        using var limited = await client.GetAsync("items");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    [Fact]
    public async Task HalfOpenProbe_OnTheOverflowPipeline_OfAPerTokenKey_AnsweredTooManyRequests_KeepsTheBreakerOpen()
    {
        // Past the budget, tokens share the overflow pipeline: its probe speaks for one token only.
        var time = new ShiftedTimeProvider();
        var client = CreateClient(time, PipelineKeyScope.PerToken);

        _handler.RespondTo("/items", HttpStatusCode.Unauthorized);
        for (var i = 0; i < PipelineKeyBudget.MaxUnprovenKeys; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "items");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"token-{i}");
            using var refused = await client.SendAsync(request);
        }

        // No Authorization header is a new key, so it lands on the overflow pipeline, whose breaker
        // already counted some of the refusals above and so opens a little sooner.
        _handler.RespondTo("/items", ServiceUnavailable);
        await Assert.ThrowsAsync<BrokenCircuitException>(async () =>
        {
            for (var i = 0; i < 100; i++)
            {
                using var failed = await client.GetAsync("items");
            }
        });

        time.Shift = BreakDurationPassed;
        // A plain status response leaves RequestMessage unset, as a custom primary handler may.
        _handler.RespondTo("/items", HttpStatusCode.TooManyRequests);
        using var probe = await client.GetAsync("items");
        Assert.Equal(HttpStatusCode.TooManyRequests, probe.StatusCode);

        await Assert.ThrowsAsync<BrokenCircuitException>(() => client.GetAsync("items"));
    }

    [Fact]
    public async Task HalfOpenProbe_OnAPerTokenKey_AnsweredTooManyRequestsWithShortRetryAfter_IsRetried()
    {
        var time = new ShiftedTimeProvider();
        var client = CreateClient(time, PipelineKeyScope.PerToken);
        await OpenOnServerErrorsAsync(client);

        time.Shift = BreakDurationPassed;
        var calls = 0;
        _handler.RespondTo("/items", () => Interlocked.Increment(ref calls) == 1
            ? TooManyRequests(retryAfterSeconds: 1)
            : new HttpResponseMessage(HttpStatusCode.OK));

        using var response = await client.GetAsync("items");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task HalfOpenProbeMark_IsClearedBeforeTheNextAttempt()
    {
        // A: the probe gets 503 and reopens the breaker, then waits its Retry-After. Meanwhile B's probe
        // closes the breaker. A's next attempt gets a 429 with a short Retry-After: no longer a probe,
        // it must be retried like any other, not handed to the caller.
        var time = new ShiftedTimeProvider();
        var client = CreateClient(time);
        await OpenOnServerErrorsAsync(client);

        // B may go only once the breaker has recorded A's 503 and reopened. The handler returning is
        // too early: the outcome still has to travel back through the breaker, and until it does the
        // breaker is half-open with A's probe in flight and refuses B (BrokenCircuitException). A's
        // retry delay starts after the breaker has recorded it, so that is the signal. Timeouts arm
        // timers too, but at their own durations (10 s / 30 s), never at the 1 s Retry-After.
        var retryDelayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        time.TimerCreated = dueTime =>
        {
            if (dueTime > TimeSpan.Zero && dueTime < TimeSpan.FromSeconds(5))
            {
                retryDelayStarted.TrySetResult();
            }
        };
        var calls = 0;
        _handler.RespondTo("/items", () =>
        {
            switch (Interlocked.Increment(ref calls))
            {
                case 1:
                    var unavailable = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    unavailable.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                    return unavailable;
                case 3:
                    return TooManyRequests(retryAfterSeconds: 1);
                default:
                    return new HttpResponseMessage(HttpStatusCode.OK);
            }
        });

        time.Shift = BreakDurationPassed;
        var a = client.GetAsync("items");
        await retryDelayStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        time.Shift = BreakDurationPassed * 2;
        using (var b = await client.GetAsync("items"))
        {
            Assert.Equal(HttpStatusCode.OK, b.StatusCode);
        }

        using var aResponse = await a;
        Assert.Equal(HttpStatusCode.OK, aResponse.StatusCode);
        Assert.Equal(4, calls);
    }

    /// <summary>Past the breaker's default break duration of 5 s.</summary>
    private static readonly TimeSpan BreakDurationPassed = TimeSpan.FromSeconds(6);

    private async Task OpenOnServerErrorsAsync(HttpClient client)
    {
        _handler.RespondTo("/items", ServiceUnavailable);
        for (var i = 0; i < 25; i++)
        {
            using var failed = await client.GetAsync("items");
        }

        await Assert.ThrowsAsync<BrokenCircuitException>(() => client.GetAsync("items"));
    }

    [Fact]
    public async Task OneFailingSite_DoesNotOpenTheBreakerForAnotherSite()
    {
        // Jira and Azure DevOps send every customer's site through the same named client.
        var client = CreateClient();
        _handler.RespondTo("/down/items", ServiceUnavailable);
        _handler.RespondTo("/up/items", HttpStatusCode.OK);

        for (var i = 0; i < 25; i++)
        {
            using var failed = await client.GetAsync("https://down.example.test/down/items");
        }

        await Assert.ThrowsAsync<BrokenCircuitException>(
            () => client.GetAsync("https://down.example.test/down/items"));

        using var response = await client.GetAsync("https://up.example.test/up/items");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task OneFailingAzureDevOpsOrganisation_DoesNotOpenTheBreakerForAnother()
    {
        // Every Azure DevOps Services organisation is on the same host, dev.azure.com.
        var client = CreateProviderClient(AzureDevOpsTaskProvider.HttpClientName);
        _handler.RespondTo("/orgA/items", ServiceUnavailable);
        _handler.RespondTo("/orgB/items", HttpStatusCode.OK);

        await OpenBreakerAsync(client, "https://dev.azure.com/orgA/items");

        using var response = await client.GetAsync("https://dev.azure.com/orgB/items");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task HalfOpenProbe_OnAnAzureDevOpsOrganisation_AnsweredWithASignInPage_KeepsTheBreakerOpen()
    {
        // An invalid PAT is answered 203 with an HTML sign-in page: a success status that speaks only
        // for the probe's token, while other tokens in the organisation may still get 5xx.
        var time = new ShiftedTimeProvider();
        var client = CreateProviderClient(AzureDevOpsTaskProvider.HttpClientName, time);
        _handler.RespondTo("/orgA/items", ServiceUnavailable);
        await OpenBreakerAsync(client, "https://dev.azure.com/orgA/items");

        time.Shift = BreakDurationPassed;
        _handler.RespondTo("/orgA/items", () => new HttpResponseMessage(HttpStatusCode.NonAuthoritativeInformation)
        {
            Content = new StringContent("<html>Sign in</html>", System.Text.Encoding.UTF8, "text/html"),
        });
        using var probe = await client.GetAsync("https://dev.azure.com/orgA/items");
        Assert.Equal(HttpStatusCode.NonAuthoritativeInformation, probe.StatusCode);

        _handler.RespondTo("/orgA/items", HttpStatusCode.OK);
        await Assert.ThrowsAsync<BrokenCircuitException>(() => client.GetAsync("https://dev.azure.com/orgA/items"));
    }

    [Fact]
    public async Task HalfOpenProbe_OnAnAzureDevOpsOrganisation_AnsweredWithARedirectToSignIn_KeepsTheBreakerOpen()
    {
        var time = new ShiftedTimeProvider();
        var client = CreateProviderClient(AzureDevOpsTaskProvider.HttpClientName, time);
        _handler.RespondTo("/orgA/items", ServiceUnavailable);
        await OpenBreakerAsync(client, "https://dev.azure.com/orgA/items");

        time.Shift = BreakDurationPassed;
        _handler.RespondTo("/orgA/items", () =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://spsprodweu1.vssps.visualstudio.com/_signin?realm=dev.azure.com");
            return redirect;
        });
        using var probe = await client.GetAsync("https://dev.azure.com/orgA/items");
        Assert.Equal(HttpStatusCode.Found, probe.StatusCode);

        _handler.RespondTo("/orgA/items", HttpStatusCode.OK);
        await Assert.ThrowsAsync<BrokenCircuitException>(() => client.GetAsync("https://dev.azure.com/orgA/items"));
    }

    [Fact]
    public async Task HalfOpenProbe_OnAnAzureDevOpsOrganisation_AnsweredWithAJson203_ClosesTheBreaker()
    {
        var time = new ShiftedTimeProvider();
        var client = CreateProviderClient(AzureDevOpsTaskProvider.HttpClientName, time);
        _handler.RespondTo("/orgA/items", ServiceUnavailable);
        await OpenBreakerAsync(client, "https://dev.azure.com/orgA/items");

        time.Shift = BreakDurationPassed;
        _handler.RespondTo("/orgA/items", () => new HttpResponseMessage(HttpStatusCode.NonAuthoritativeInformation)
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
        });
        using var probe = await client.GetAsync("https://dev.azure.com/orgA/items");
        Assert.Equal(HttpStatusCode.NonAuthoritativeInformation, probe.StatusCode);

        _handler.RespondTo("/orgA/items", HttpStatusCode.OK);
        using var next = await client.GetAsync("https://dev.azure.com/orgA/items");
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    [Fact]
    public async Task OneFailingGitHubToken_DoesNotOpenTheBreakerForAnotherToken()
    {
        // Every GitHub caller is on api.github.com.
        var client = CreateProviderClient(GitHubTaskProvider.HttpClientName);
        _handler.RespondTo("/search/issues", ServiceUnavailable);

        await OpenBreakerAsync(client, "search/issues", token: "token-a");

        using var other = Request("search/issues", token: "token-b");
        using var response = await client.SendAsync(other);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Theory]
    // One fixed host for every customer, the token in the Authorization header.
    [InlineData(MondayTaskProvider.HttpClientName, "https://api.monday.com/v2")]
    [InlineData(ClickUpTaskProvider.HttpClientName, "https://api.clickup.com/api/v2/team")]
    public async Task OneFailingToken_DoesNotOpenTheBreakerForAnotherToken(string clientName, string url)
    {
        var client = CreateProviderClient(clientName);
        _handler.RespondTo(new Uri(url).AbsolutePath, ServiceUnavailable);

        await OpenBreakerAsync(client, url, token: "token-a");

        using var other = Request(url, token: "token-b");
        using var response = await client.SendAsync(other);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task OneFailingTrelloToken_DoesNotOpenTheBreakerForAnotherToken()
    {
        // Trello takes the token in the query string, not a header.
        var client = CreateProviderClient(TrelloTaskProvider.HttpClientName);
        _handler.RespondTo("/1/members/me/boards", ServiceUnavailable);

        await OpenBreakerAsync(client, "https://api.trello.com/1/members/me/boards?key=k&token=token-a");

        using var response = await client.GetAsync("https://api.trello.com/1/members/me/boards?key=k&token=token-b");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);

        await Assert.ThrowsAsync<BrokenCircuitException>(
            () => client.GetAsync("https://api.trello.com/1/members/me/boards?key=k&token=token-a"));
    }

    [Fact]
    public async Task GitHubTokens_SetAsDefaultHeaders_GetTheirOwnBreakers()
    {
        // GitHubTaskProvider sets the token on DefaultRequestHeaders, which HttpClient copies onto
        // the request before the resilience handler reads it.
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddGitHubIntegration(configuration);
        services.AddHttpClient(GitHubTaskProvider.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => _handler);
        var factory = services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        _handler.RespondTo("/search/issues", ServiceUnavailable);

        var clientA = factory.CreateClient(GitHubTaskProvider.HttpClientName);
        clientA.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "token-a");
        await OpenBreakerAsync(clientA, "search/issues");

        var clientB = factory.CreateClient(GitHubTaskProvider.HttpClientName);
        clientB.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "token-b");
        using var response = await clientB.GetAsync("search/issues");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task GitHubToken_FailingAlone_StillOpensItsOwnBreaker()
    {
        var client = CreateProviderClient(GitHubTaskProvider.HttpClientName);
        _handler.RespondTo("/search/issues", ServiceUnavailable);

        await OpenBreakerAsync(client, "search/issues", token: "token-a");

        using var again = Request("search/issues", token: "token-a");
        await Assert.ThrowsAsync<BrokenCircuitException>(() => client.SendAsync(again));
    }

    [Theory]
    // Credentials typed into a base URL stay out of the key: the same site, one breaker.
    [InlineData(null, "https://user:secret@down.example.test/down/items", "https://down.example.test/down/items")]
    // Azure DevOps reads organisation names case-insensitively; Uri decodes the unreserved %41 itself.
    [InlineData(AzureDevOpsTaskProvider.HttpClientName, "https://dev.azure.com/OrgA/items", "https://dev.azure.com/orga/items")]
    [InlineData(AzureDevOpsTaskProvider.HttpClientName, "https://dev.azure.com/Org%41/items", "https://dev.azure.com/orga/items")]
    public async Task SameAddress_WrittenDifferently_SharesOneBreaker(string? providerClient, string failingUrl, string sameAddressUrl)
    {
        var client = providerClient is null ? CreateClient() : CreateProviderClient(providerClient);
        _handler.RespondTo(new Uri(failingUrl).AbsolutePath, ServiceUnavailable);
        // A 503 too, not an answer: with a key of its own this URL would get it instead of the exception.
        _handler.RespondTo(new Uri(sameAddressUrl).AbsolutePath, ServiceUnavailable);

        await OpenBreakerAsync(client, failingUrl);

        await Assert.ThrowsAsync<BrokenCircuitException>(() => client.GetAsync(sameAddressUrl));
    }

    [Fact]
    public void AddressAndAuthorization_HoldsAHashOfTheToken_NeverTheToken()
    {
        using var request = Request("https://user:secret@api.github.com/search/issues", token: "ghp_secret-token");

        var key = IntegrationPipelineKeys.AddressAndAuthorization(request);

        Assert.StartsWith("https://api.github.com#", key);
        Assert.Equal("https://api.github.com#".Length + 16, key.Length);
        Assert.DoesNotContain("secret", key);
    }

    [Fact]
    public void AddressAndAuthorization_WithoutAuthorization_IsTheAddress()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/search/issues");

        Assert.Equal("https://api.github.com", IntegrationPipelineKeys.AddressAndAuthorization(request));
    }

    [Fact]
    public void TrelloPipelineKey_HoldsAHashOfTheToken_NeverTheToken()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, "https://api.trello.com/1/members/me?key=api-key&token=trello-secret-token");

        var key = TrelloHttp.PipelineKey(request);

        Assert.StartsWith("https://api.trello.com#", key);
        Assert.Equal("https://api.trello.com#".Length + 16, key.Length);
        Assert.DoesNotContain("secret", key);
    }

    [Fact]
    public void TrelloPipelineKey_WithoutToken_IsTheAddress()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.trello.com/1/members/me");

        Assert.Equal("https://api.trello.com", TrelloHttp.PipelineKey(request));
    }

    [Fact]
    public void Address_OfARelativeUri_Throws()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "items");

        Assert.Throws<InvalidOperationException>(() => IntegrationPipelineKeys.Address(request));
    }

    [Fact]
    public void AddIntegrationResilience_WithoutAKey_Throws()
    {
        var builder = new ServiceCollection().AddHttpClient(ClientName);

        Assert.Throws<ArgumentNullException>(() => builder.AddIntegrationResilience(pipelineKey: null!));
    }

    [Fact]
    public async Task AddressesBeyondTheUnprovenBudget_ShareOneBreaker()
    {
        // Addresses that never answered successfully, such as base URLs a user mistyped, use up the
        // 100 pipelines kept for unproven keys: 99 probes, because the resilience library takes one
        // place when it checks the selector with a placeholder request. A 404 is not retried.
        var client = CreateClient();
        _handler.RespondTo("/probe", HttpStatusCode.NotFound);
        _handler.RespondTo("/items", ServiceUnavailable);
        await ProbeAsync(client, count: 99);

        await FailUntilOpenAsync(client, "https://down.example.test/items");

        await Assert.ThrowsAsync<BrokenCircuitException>(
            () => client.GetAsync("https://other-new.example.test/items"));
    }

    [Fact]
    public async Task AddressThatAnswered_GetsItsOwnBreaker_AfterTheUnprovenBudgetIsUsed()
    {
        var client = CreateClient();
        _handler.RespondTo("/probe", HttpStatusCode.NotFound);
        _handler.RespondTo("/items", ServiceUnavailable);
        _handler.RespondTo("/up", HttpStatusCode.OK);
        await ProbeAsync(client, count: 99);

        // Through the shared pipeline, which proves the address; its next call gets its own.
        using (var first = await client.GetAsync("https://up.example.test/up"))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        await FailUntilOpenAsync(client, "https://down.example.test/items");

        using var response = await client.GetAsync("https://up.example.test/up");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AddressThatAnswersOnARetry_IsProvenToo()
    {
        // The key travels on the request's options, which the retry must carry to the answer.
        var client = CreateClient();
        _handler.RespondTo("/probe", HttpStatusCode.NotFound);
        _handler.RespondTo("/items", ServiceUnavailable);
        await ProbeAsync(client, count: 99);
        _handler.EnqueueResponse(ServiceUnavailable);
        _handler.EnqueueResponse(HttpStatusCode.OK);

        using (var first = await client.GetAsync("https://up.example.test/up"))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        await FailUntilOpenAsync(client, "https://down.example.test/items");

        _handler.EnqueueResponse(HttpStatusCode.OK);
        using var response = await client.GetAsync("https://up.example.test/up");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>
    /// Opens the breaker of the pipeline a URL shares with others: their successes there change
    /// how many failures it takes, so this calls until it opens rather than a fixed number of times.
    /// </summary>
    private static async Task FailUntilOpenAsync(HttpClient client, string url)
    {
        for (var i = 0; i < 50; i++)
        {
            try
            {
                using var failed = await client.GetAsync(url);
            }
            catch (BrokenCircuitException)
            {
                return;
            }
        }

        Assert.Fail($"The breaker for {url} did not open.");
    }

    private static async Task ProbeAsync(HttpClient client, int count)
    {
        for (var i = 0; i < count; i++)
        {
            using var probe = await client.GetAsync($"https://probe{i}.example.test/probe");
            Assert.Equal(HttpStatusCode.NotFound, probe.StatusCode);
        }
    }

    /// <summary>
    /// The named client a provider registers, with its own pipeline key, sending to the mock handler.
    /// </summary>
    private HttpClient CreateProviderClient(string clientName, TimeProvider? time = null)
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        if (time is not null)
        {
            services.AddSingleton(time);
        }

        services.AddAzureDevOpsIntegration(configuration);
        services.AddGitHubIntegration(configuration);
        services.AddMondayIntegration();
        services.AddClickUpIntegration();
        services.AddTrelloIntegration();
        services.AddHttpClient(clientName).ConfigurePrimaryHttpMessageHandler(() => _handler);

        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient(clientName);
    }

    /// <summary>Each call is tried four times; 25 calls give the breaker's minimum throughput of 100.</summary>
    private static async Task OpenBreakerAsync(HttpClient client, string url, string? token = null)
    {
        for (var i = 0; i < 25; i++)
        {
            using var request = Request(url, token);
            using var failed = await client.SendAsync(request);
        }

        using var last = Request(url, token);
        await Assert.ThrowsAsync<BrokenCircuitException>(() => client.SendAsync(last));
    }

    private static HttpRequestMessage Request(string url, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.RelativeOrAbsolute));

        if (token is not null)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }

        return request;
    }

    [Fact]
    public async Task TooManyRequests_CountAsSuccesses_WhenMixedWithServerErrors()
    {
        // Polly has no neutral outcome, so 60 rate-limited calls are 60 successes: the breaker opens
        // only once server errors reach half of what it saw, after 60 failed attempts (15 calls).
        var client = CreateClient();
        _handler.RespondTo("/limited", () => TooManyRequests(retryAfterSeconds: 60));
        _handler.RespondTo("/failing", ServiceUnavailable);

        for (var i = 0; i < 60; i++)
        {
            using var limited = await client.GetAsync("limited");
        }

        var callsBeforeOpen = 0;
        while (callsBeforeOpen < 30)
        {
            try
            {
                using var failed = await client.GetAsync("failing");
                callsBeforeOpen++;
            }
            catch (BrokenCircuitException)
            {
                break;
            }
        }

        Assert.Equal(15, callsBeforeOpen);
    }

    /// <summary>A 503 that asks for no pause, so the retries do not slow the test down.</summary>
    private static HttpResponseMessage ServiceUnavailable()
    {
        var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
        response.Headers.Add("Retry-After", "0");
        return response;
    }

    [Fact]
    public async Task ConnectTimeout_IsStillRetried()
    {
        // HttpClient reports a connect timeout as a cancellation wrapping a TimeoutException.
        _handler.EnqueueException(new TaskCanceledException("connect timed out", new TimeoutException()));
        _handler.EnqueueResponse(HttpStatusCode.OK);

        using var response = await CreateClient().GetAsync("items");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _handler.SentRequests.Count);
    }
}
