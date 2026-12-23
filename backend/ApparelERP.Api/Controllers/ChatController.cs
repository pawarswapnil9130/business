using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;

namespace ApparelERP.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ChatController : ControllerBase
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;

    public ChatController(IHttpClientFactory httpClientFactory, IConfiguration configuration)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
    }

    public class PortalChatRequest
    {
        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("session_id")]
        public string SessionId { get; set; } = "default";
    }

    [HttpGet("health")]
    public async Task<IActionResult> Health()
    {
        try
        {
            var client = CreateAiClient();
            var resp = await client.GetAsync("/health");
            var body = await resp.Content.ReadAsStringAsync();
            return Content(body, "application/json");
        }
        catch
        {
            return StatusCode(503, new { status = "unavailable", message = "Python AI service is not running." });
        }
    }

    [HttpPost]
    public async Task<IActionResult> Chat([FromBody] PortalChatRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
            return BadRequest(new { message = "Message cannot be empty." });

        try
        {
            var client = CreateAiClient();
            var json = JsonSerializer.Serialize(request);
            using var forward = new HttpRequestMessage(HttpMethod.Post, "/chat")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };

            if (Request.Headers.TryGetValue("Authorization", out var authHeader) &&
                AuthenticationHeaderValue.TryParse(authHeader.ToString(), out var parsedAuth))
            {
                forward.Headers.Authorization = parsedAuth;
            }

            var resp = await client.SendAsync(forward);
            var body = await resp.Content.ReadAsStringAsync();

            return new ContentResult
            {
                StatusCode = (int)resp.StatusCode,
                Content = body,
                ContentType = "application/json"
            };
        }
        catch (HttpRequestException)
        {
            return StatusCode(503, new { message = "AI assistant is temporarily unavailable." });
        }
    }

    private HttpClient CreateAiClient()
    {
        var client = _httpClientFactory.CreateClient("AiService");
        var baseUrl = _configuration["AiService:BaseUrl"] ?? "http://localhost:8000";
        client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(30);
        return client;
    }
}
