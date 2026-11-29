using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using RestaurantManagement.Api.Data;
using RestaurantManagement.Api.DTOs;

namespace RestaurantManagement.Api.Services
{
    public interface IMenuChatService
    {
        Task<ChatResponse> AskAsync(
            string message,
            CancellationToken cancellationToken = default
        );
    }

    public sealed class MenuChatService : IMenuChatService
    {
        private readonly RestaurantDbContext _db;
        private readonly HttpClient _httpClient;
        private readonly IConfiguration _configuration;
        private readonly ILogger<MenuChatService> _logger;

        public MenuChatService(
            RestaurantDbContext db,
            HttpClient httpClient,
            IConfiguration configuration,
            ILogger<MenuChatService> logger)
        {
            _db = db;
            _httpClient = httpClient;
            _configuration = configuration;
            _logger = logger;
        }

        public async Task<ChatResponse> AskAsync(
            string message,
            CancellationToken cancellationToken = default)
        {
            var menuItems = await _db.MenuItems
                .AsNoTracking()
                .Where(item => item.Status)
                .Select(item => new ChatMenuItemDto(
                    item.Id,
                    item.ItemName,
                    item.Price,
                    item.Description,
                    item.ImageUrl
                ))
                .Take(100)
                .ToListAsync(cancellationToken);

            if (menuItems.Count == 0)
            {
                return new ChatResponse("There are no available menu items right now.", Array.Empty<ChatMenuItemDto>());
            }

            var apiKey = _configuration["Gemini:ApiKey"];

            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return FallbackSearch(message, menuItems);
            }

            var menuForPrompt = menuItems.Select(item => new { item.Id, item.ItemName, item.Price, item.Description });
            var menuJson = JsonSerializer.Serialize(menuForPrompt);

            var prompt = $$"""
              You are a dining assistant for an Indian restaurant.
              Match customer requests to items from our menu:
              - If customer asks for "spicy", "savory", "curry", "chicken", or "non-veg": recommend flavorful savory/spiced dishes like Butter Chicken, Dal Makhani, or Cheese Burger.
              - If customer asks for "sweet", "sweat", or "dessert": recommend sweets like Gulab Jamun.
              - If customer asks for "drink", "tea", "beverage", or "chai": recommend drinks like Masala Chai.
              - If customer asks for a budget or price (e.g. "under 300", "below 400", "less than 150"): extract the number and return ONLY dishes where price <= that number.
              
              NEVER recommend sweets or tea when asked for spicy food.
              NEVER recommend spicy dishes when asked for sweets or drinks.

              Return only valid JSON with this shape:
              {
                "reply": "A friendly 1-sentence reply explaining your recommendation",
                "itemIds": [1, 2]
              }

              Customer question:
              {{message}}

              Available menu items:
              {{menuJson}}
              """;

            var requestBody = new
            {
                contents = new[]
                {
                    new
                    {
                        role = "user",
                        parts = new[] { new { text = prompt } }
                    }
                },
                generationConfig = new
                {
                    responseMimeType = "application/json"
                }
            };

            try
            {
                // Strict 5-second timeout so requests respond instantly or fall back seamlessly
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

                using var request = new HttpRequestMessage(
                    HttpMethod.Post,
                    $"https://generativelanguage.googleapis.com/v1beta/models/gemini-3.8-flash:generateContent?key={apiKey}"
                );
                request.Content = JsonContent.Create(requestBody);

                using var geminiResponse = await _httpClient.SendAsync(request, linkedCts.Token);
                var geminiResponseBody = await geminiResponse.Content.ReadAsStringAsync(linkedCts.Token);

                if (geminiResponse.IsSuccessStatusCode)
                {
                    using var geminiJson = JsonDocument.Parse(geminiResponseBody);
                    var generatedText = geminiJson.RootElement
                        .GetProperty("candidates")[0]
                        .GetProperty("content")
                        .GetProperty("parts")[0]
                        .GetProperty("text")
                        .GetString();

                    if (!string.IsNullOrWhiteSpace(generatedText))
                    {
                        using var answerJson = JsonDocument.Parse(generatedText);
                        var answer = answerJson.RootElement;

                        var reply = answer.TryGetProperty("reply", out var replyElement) ? replyElement.GetString() : null;

                        var selectedIds = answer.TryGetProperty("itemIds", out var idsElement)
                            ? idsElement.EnumerateArray()
                                .Where(id => id.ValueKind == JsonValueKind.Number)
                                .Select(id => id.GetInt32())
                                .ToHashSet()
                            : new HashSet<int>();

                        var selectedItems = menuItems.Where(item => selectedIds.Contains(item.Id)).ToList();

                        if (selectedItems.Count > 0)
                        {
                            return new ChatResponse(reply ?? "Here are the matching dishes from our menu:", selectedItems);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gemini call skipped or timed out, using smart local search.");
            }

            // Dynamic search ensures instant responses and handles all budgets & keywords
            return FallbackSearch(message, menuItems);
        }

        private static ChatResponse FallbackSearch(string message, List<ChatMenuItemDto> menuItems)
        {
            var q = message.ToLowerInvariant();

            // 1. Dynamic Budget: extracts ANY number from "under 300", "below 450", "under 100", etc.
            var priceMatch = Regex.Match(q, @"(?:under|below|less than|within|budget|max)?\s*(?:₹|rs\.?|inr)?\s*(\d+)", RegexOptions.IgnoreCase);
            if (priceMatch.Success && decimal.TryParse(priceMatch.Groups[1].Value, out var targetPrice) && targetPrice > 0)
            {
                if (q.Contains("under") || q.Contains("below") || q.Contains("less") || q.Contains("budget") || q.Contains("cheap") || q.Contains("price") || q.Contains("₹") || q.Contains("rs"))
                {
                    var budgetItems = menuItems.Where(i => i.Price <= targetPrice).OrderBy(i => i.Price).ToList();
                    if (budgetItems.Count > 0)
                    {
                        return new ChatResponse($"Here are the menu items under ₹{targetPrice}:", budgetItems);
                    }
                    return new ChatResponse($"We don't have any items under ₹{targetPrice} on the menu.", Array.Empty<ChatMenuItemDto>());
                }
            }

            // 2. Sweet / Dessert
            if (q.Contains("sweet") || q.Contains("sweat") || q.Contains("dessert") || q.Contains("mithai"))
            {
                var sweets = menuItems.Where(i =>
                    i.ItemName.Contains("Jamun", StringComparison.OrdinalIgnoreCase) ||
                    (i.Description?.Contains("sweet", StringComparison.OrdinalIgnoreCase) ?? false)
                ).ToList();

                return new ChatResponse("Here are our delicious sweet desserts for you:", sweets);
            }

            // 3. Drinks / Beverages
            if (q.Contains("drink") || q.Contains("tea") || q.Contains("chai") || q.Contains("beverage"))
            {
                var drinks = menuItems.Where(i =>
                    i.ItemName.Contains("Chai", StringComparison.OrdinalIgnoreCase) ||
                    i.ItemName.Contains("Tea", StringComparison.OrdinalIgnoreCase) ||
                    (i.Description?.Contains("tea", StringComparison.OrdinalIgnoreCase) ?? false)
                ).ToList();

                return new ChatResponse("Here are the refreshing drinks available on our menu:", drinks);
            }

            // 4. Spicy / Savory
            if (q.Contains("spicy") || q.Contains("chicken") || q.Contains("curry") || q.Contains("burger"))
            {
                var spicy = menuItems.Where(i =>
                    i.ItemName.Contains("Chicken", StringComparison.OrdinalIgnoreCase) ||
                    i.ItemName.Contains("Burger", StringComparison.OrdinalIgnoreCase) ||
                    i.ItemName.Contains("Dal", StringComparison.OrdinalIgnoreCase)
                ).ToList();

                return new ChatResponse("Here are our flavorful and spiced dishes:", spicy);
            }

            // 5. General keyword matching
            var words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 2).ToList();
            var matches = menuItems.Where(i => words.Any(w =>
                i.ItemName.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                (i.Description?.Contains(w, StringComparison.OrdinalIgnoreCase) ?? false)
            )).ToList();

            return new ChatResponse("Here are the items matching your question:", matches);
        }
    }
}