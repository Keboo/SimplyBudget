using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Azure.Core;
using Azure.Identity;

using Polly;

namespace SimplyBudgetWeb.Services;

public sealed class FoundryReceiptRequestException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class FoundryReceiptClient(
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory,
    TokenCredential? credential = null)
{
    public const string HttpClientName = "foundry-receipts";
    private const string TokenScope = "https://cognitiveservices.azure.com/.default";

    private readonly string? deployment = configuration["Receipts:FoundryCornerDeployment"];
    private readonly Uri? serviceUri = Uri.TryCreate(configuration["Receipts:FoundryEndpoint"], UriKind.Absolute, out var uri)
        ? uri
        : null;
    private readonly Lazy<TokenCredential> tokenCredential = new(() => credential ?? new DefaultAzureCredential(
        new DefaultAzureCredentialOptions { ManagedIdentityClientId = configuration["AZURE_CLIENT_ID"] }));

    public bool IsConfigured => serviceUri is not null && !string.IsNullOrWhiteSpace(deployment);

    public async Task<string> CompleteAsync(
        byte[] image,
        string contentType,
        string instructions,
        string prompt,
        JsonNode responseFormat,
        CancellationToken cancellationToken)
    {
        if (serviceUri is null || string.IsNullOrWhiteSpace(deployment))
            throw new ReceiptIntegrationNotConfiguredException("Foundry receipt analysis is not configured.");

        var token = await tokenCredential.Value.GetTokenAsync(new TokenRequestContext([TokenScope]), cancellationToken);
        var body = new JsonObject
        {
            ["model"] = deployment,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = instructions },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(
                        new JsonObject { ["type"] = "text", ["text"] = prompt },
                        new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject
                            {
                                ["url"] = $"data:{contentType};base64,{Convert.ToBase64String(image)}",
                                ["detail"] = "high",
                            },
                        }),
                }),
            ["response_format"] = responseFormat.DeepClone(),
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(serviceUri, "openai/v1/chat/completions"))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);

        try
        {
            using var response = await httpClientFactory.CreateClient(HttpClientName)
                .SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new FoundryReceiptRequestException($"Foundry returned HTTP {(int)response.StatusCode}.");
            return ReadMessageContent(await response.Content.ReadAsStringAsync(cancellationToken));
        }
        catch (HttpRequestException exception)
        {
            throw new FoundryReceiptRequestException("Foundry could not be reached.", exception);
        }
        catch (ExecutionRejectedException exception)
        {
            throw new FoundryReceiptRequestException("Foundry is temporarily unavailable.", exception);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new FoundryReceiptRequestException("Foundry did not respond in time.", exception);
        }
    }

    private static string ReadMessageContent(string responseText)
    {
        try
        {
            using var document = JsonDocument.Parse(responseText);
            var message = document.RootElement.GetProperty("choices")[0].GetProperty("message");
            if (message.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.String)
                throw new FoundryReceiptRequestException("Foundry declined to analyze the image.");
            return message.GetProperty("content").GetString()
                ?? throw new FoundryReceiptRequestException("Foundry returned no content.");
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new FoundryReceiptRequestException("Foundry returned an unexpected response.", exception);
        }
    }
}
