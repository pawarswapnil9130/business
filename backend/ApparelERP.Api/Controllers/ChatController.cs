using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ApparelERP.Api.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace ApparelERP.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ChatController : ControllerBase
{
    private const string GroqEndpoint = "https://api.groq.com/openai/v1/chat/completions";

    private static readonly Dictionary<string, string> Policies = new(StringComparer.OrdinalIgnoreCase)
    {
        ["moq"] = "Orders are placed in Sets (typically 4 pcs per set, e.g. sizes 38, 40, 42, 44). Minimum order is 1 set per SKU.",
        ["payments"] = "We support instant online payment via Razorpay (UPI, Cards, NetBanking) and Manual Bank Transfer (NEFT/RTGS/UPI) with proof upload.",
        ["registration"] = "Click 'Register Shop' / 'Apply for Account' in the portal header to submit your shop and GST details. Once approved, log in with Phone + OTP (no password needed).",
        ["custom_orders"] = "We currently fulfill orders from our active wholesale catalog in standard sets. Custom orders are not supported on the portal.",
        ["general"] = "Casa Enterprises is a B2B wholesale apparel portal. Log in with your registered phone + OTP to view tier pricing and place set orders."
    };

    private static readonly JsonArray ToolDefinitions = JsonNode.Parse("""
    [
      {
        "type": "function",
        "function": {
          "name": "search_products",
          "description": "Search Casa Enterprises wholesale catalog by keyword or max price. Returns wholesale prices and exact stock only if the customer is logged in.",
          "parameters": {
            "type": "object",
            "properties": {
              "query": { "type": "string", "description": "Product name, category, color, or brand (e.g. 'cotton shirt')." },
              "max_price": { "type": "number", "description": "Maximum price per piece in INR (logged-in only)." }
            },
            "required": []
          }
        }
      },
      {
        "type": "function",
        "function": {
          "name": "get_my_orders",
          "description": "Fetch the logged-in customer's recent wholesale orders and statuses.",
          "parameters": { "type": "object", "properties": {}, "required": [] }
        }
      },
      {
        "type": "function",
        "function": {
          "name": "get_b2b_policy",
          "description": "Get Casa Enterprises B2B rules on MOQ/sets, payment methods, registration, custom orders, or general portal info.",
          "parameters": {
            "type": "object",
            "properties": {
              "topic": {
                "type": "string",
                "enum": ["moq", "payments", "registration", "custom_orders", "general"]
              }
            },
            "required": ["topic"]
          }
        }
      }
    ]
    """)!.AsArray();

    private readonly ApparelDbContext _context;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly IMemoryCache _cache;
    private readonly ILogger<ChatController> _logger;

    public ChatController(
        ApparelDbContext context,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        IMemoryCache cache,
        ILogger<ChatController> logger)
    {
        _context = context;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _cache = cache;
        _logger = logger;
    }

    public class PortalChatRequest
    {
        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("session_id")]
        public string SessionId { get; set; } = "default";
    }

    private sealed class ChatTurn
    {
        [JsonPropertyName("role")]
        public string Role { get; set; } = string.Empty;

        [JsonPropertyName("content")]
        public string Content { get; set; } = string.Empty;
    }

    [HttpGet("health")]
    public IActionResult Health()
    {
        var apiKey = GetGroqApiKey();
        return Ok(new
        {
            status = "ok",
            groq_configured = !string.IsNullOrWhiteSpace(apiKey),
            model = _configuration["Groq:Model"] ?? "openai/gpt-oss-120b"
        });
    }

    [HttpPost]
    public async Task<IActionResult> Chat([FromBody] PortalChatRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
            return BadRequest(new { message = "Message cannot be empty." });

        var apiKey = GetGroqApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
            return StatusCode(503, new { message = "AI assistant is not configured (Groq API key missing)." });

        var sessionId = string.IsNullOrWhiteSpace(request.SessionId) ? "default" : request.SessionId.Trim();
        var cacheKey = $"casa_ai_history:{sessionId}";
        var history = _cache.Get<List<ChatTurn>>(cacheKey) ?? new List<ChatTurn>();

        var customerId = GetAuthenticatedCustomerId();

        var messages = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "system",
                ["content"] =
                    "You are Casa AI Assistant, the B2B Wholesale Assistant for Casa Enterprises. " +
                    "Always use tools to look up real products, orders, or policies—never guess prices, stock, URLs, phone numbers, or emails. " +
                    "Your portal uses Phone + OTP login only (no password login). " +
                    "Keep replies short, clean, and chat-friendly: use short bullet points, NO wide Markdown tables, and max 5-6 lines unless asked for details."
            }
        };

        foreach (var turn in history)
        {
            messages.Add(new JsonObject
            {
                ["role"] = turn.Role,
                ["content"] = turn.Content
            });
        }

        messages.Add(new JsonObject
        {
            ["role"] = "user",
            ["content"] = request.Message
        });

        var primaryModel = _configuration["Groq:Model"] ?? "openai/gpt-oss-120b";
        var fallbackModel = _configuration["Groq:FallbackModel"] ?? "openai/gpt-oss-20b";
        var replyText = string.Empty;

        try
        {
            for (var i = 0; i < 4; i++)
            {
                var choiceMessage = await CallGroqAsync(apiKey, primaryModel, fallbackModel, messages, cancellationToken);
                if (choiceMessage == null)
                    break;

                var toolCalls = choiceMessage["tool_calls"]?.AsArray();
                if (toolCalls == null || toolCalls.Count == 0)
                {
                    replyText = (choiceMessage["content"]?.GetValue<string>() ?? string.Empty).Trim();
                    break;
                }

                messages.Add(new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = choiceMessage["content"]?.GetValue<string>() ?? string.Empty,
                    ["tool_calls"] = JsonNode.Parse(toolCalls.ToJsonString())
                });

                foreach (var tc in toolCalls)
                {
                    var tcId = tc?["id"]?.GetValue<string>() ?? string.Empty;
                    var fnName = tc?["function"]?["name"]?.GetValue<string>() ?? string.Empty;
                    var fnArgsRaw = tc?["function"]?["arguments"]?.GetValue<string>() ?? "{}";

                    JsonObject args;
                    try
                    {
                        args = JsonNode.Parse(fnArgsRaw)?.AsObject() ?? new JsonObject();
                    }
                    catch
                    {
                        args = new JsonObject();
                    }

                    var toolOutput = await ExecuteToolAsync(fnName, args, customerId, cancellationToken);
                    messages.Add(new JsonObject
                    {
                        ["role"] = "tool",
                        ["tool_call_id"] = tcId,
                        ["content"] = toolOutput
                    });
                }
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Groq API request failed.");
            return StatusCode(503, new { message = "AI assistant is temporarily unavailable. Please try again shortly." });
        }
        catch (TaskCanceledException)
        {
            return StatusCode(504, new { message = "AI assistant timed out. Please try again." });
        }

        if (string.IsNullOrWhiteSpace(replyText))
            replyText = "I couldn't complete that request right now. Please try again.";

        history.Add(new ChatTurn { Role = "user", Content = request.Message });
        history.Add(new ChatTurn { Role = "assistant", Content = replyText });
        if (history.Count > 16)
            history = history.Skip(history.Count - 16).ToList();

        _cache.Set(cacheKey, history, new MemoryCacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromMinutes(30)
        });

        return Ok(new { reply = replyText, session_id = sessionId });
    }

    private string? GetGroqApiKey()
    {
        return _configuration["Groq:ApiKey"] is { Length: > 0 } k
            ? k
            : Environment.GetEnvironmentVariable("GROQ_API_KEY");
    }

    private int? GetAuthenticatedCustomerId()
    {
        if (User.Identity?.IsAuthenticated != true || !User.IsInRole("CUSTOMER"))
            return null;

        var claim = User.FindFirst("CustomerId");
        return claim != null && int.TryParse(claim.Value, out var cid) ? cid : null;
    }

    private async Task<JsonObject?> CallGroqAsync(
        string apiKey,
        string primaryModel,
        string fallbackModel,
        JsonArray messages,
        CancellationToken cancellationToken)
    {
        var resp = await SendGroqRequestAsync(apiKey, primaryModel, messages, cancellationToken);
        if (resp.StatusCode == HttpStatusCode.TooManyRequests && !string.IsNullOrWhiteSpace(fallbackModel))
        {
            _logger.LogWarning("Groq model {Model} rate-limited; falling back to {Fallback}.", primaryModel, fallbackModel);
            resp.Dispose();
            resp = await SendGroqRequestAsync(apiKey, fallbackModel, messages, cancellationToken);
        }

        using (resp)
        {
            var body = await resp.Content.ReadAsStringAsync(cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogError("Groq API error {Status}: {Body}", resp.StatusCode, body);
                throw new HttpRequestException($"Groq returned {(int)resp.StatusCode}");
            }

            var root = JsonNode.Parse(body)?.AsObject();
            return root?["choices"]?[0]?["message"]?.AsObject();
        }
    }

    private async Task<HttpResponseMessage> SendGroqRequestAsync(
        string apiKey,
        string model,
        JsonArray messages,
        CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient("Groq");
        client.Timeout = TimeSpan.FromSeconds(30);

        var payload = new JsonObject
        {
            ["model"] = model,
            ["messages"] = JsonNode.Parse(messages.ToJsonString()),
            ["tools"] = JsonNode.Parse(ToolDefinitions.ToJsonString()),
            ["tool_choice"] = "auto",
            ["temperature"] = 0.2,
            ["max_tokens"] = 900
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, GroqEndpoint)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        return await client.SendAsync(req, cancellationToken);
    }

    private async Task<string> ExecuteToolAsync(
        string name,
        JsonObject args,
        int? customerId,
        CancellationToken cancellationToken)
    {
        if (name == "get_b2b_policy")
        {
            var topic = args["topic"]?.GetValue<string>() ?? "general";
            var policy = Policies.TryGetValue(topic, out var text) ? text : Policies["general"];
            return JsonSerializer.Serialize(new { policy });
        }

        if (name == "get_my_orders")
        {
            if (customerId == null)
                return JsonSerializer.Serialize(new { error = "User is not logged in. Ask them to log in with Phone + OTP to view orders." });

            var orders = await _context.SalesOrders
                .Include(so => so.Items)
                .ThenInclude(i => i.Product)
                .Where(so => so.CustomerId == customerId.Value)
                .OrderByDescending(so => so.SalesDate)
                .Take(5)
                .Select(so => new
                {
                    so.Id,
                    so.InvoiceNo,
                    so.OrderStatus,
                    so.FinalAmount,
                    so.SalesDate,
                    itemsCount = so.Items.Count
                })
                .ToListAsync(cancellationToken);

            return JsonSerializer.Serialize(new { orders });
        }

        if (name == "search_products")
        {
            var query = (args["query"]?.GetValue<string>() ?? string.Empty).Trim().ToLowerInvariant();
            decimal? maxPrice = null;
            if (args["max_price"] != null && decimal.TryParse(args["max_price"]!.ToString(), out var parsedMax))
                maxPrice = parsedMax;

            var isLoggedIn = false;
            var isDistributor = false;
            if (customerId != null)
            {
                var customer = await _context.Customers.FindAsync(new object[] { customerId.Value }, cancellationToken);
                if (customer != null && customer.Status == "ACTIVE")
                {
                    isLoggedIn = true;
                    isDistributor = customer.CustomerType.Equals("DISTRIBUTOR", StringComparison.OrdinalIgnoreCase);
                }
            }

            var stockMap = await _context.StockSummaries
                .ToDictionaryAsync(s => s.ProductId, s => s.CurrentStock, cancellationToken);

            var products = await _context.Products
                .Where(p => p.IsActive)
                .OrderBy(p => p.Category)
                .ThenBy(p => p.Name)
                .ToListAsync(cancellationToken);

            var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var matches = new List<object>();

            foreach (var p in products)
            {
                var haystack = $"{p.Name} {p.Category} {p.DesignBrand} {p.Color} {p.Size}".ToLowerInvariant();
                if (tokens.Length > 0 && !tokens.All(t => haystack.Contains(t)))
                    continue;

                var stock = stockMap.GetValueOrDefault(p.Id, 0);
                var setSize = p.SetSize > 0 ? p.SetSize : 4;
                var setRatio = !string.IsNullOrWhiteSpace(p.SetRatio) ? p.SetRatio : "38, 40, 42, 44";

                if (isLoggedIn)
                {
                    var tierPrice = isDistributor && p.DistributorPrice > 0 ? p.DistributorPrice : p.SellingPrice;
                    if (maxPrice.HasValue && tierPrice > maxPrice.Value)
                        continue;

                    matches.Add(new
                    {
                        p.Id,
                        p.Name,
                        p.Category,
                        p.DesignBrand,
                        p.Color,
                        p.Size,
                        price = tierPrice,
                        setSize,
                        setRatio,
                        p.GstPercent,
                        availableStock = stock,
                        availableSets = stock / setSize
                    });
                }
                else
                {
                    matches.Add(new
                    {
                        p.Id,
                        p.Name,
                        p.Category,
                        p.DesignBrand,
                        p.Color,
                        p.Size,
                        setSize,
                        setRatio,
                        available = (stock / setSize) > 0
                    });
                }
            }

            return JsonSerializer.Serialize(new
            {
                logged_in = isLoggedIn,
                total_matches = matches.Count,
                products = matches.Take(8).ToList()
            });
        }

        return JsonSerializer.Serialize(new { error = $"Unknown tool: {name}" });
    }
}
