using System.ComponentModel.DataAnnotations;

namespace RestaurantManagement.Api.DTOs
{
    public sealed class ChatRequest
    {
        [Required]
        [StringLength(500)]
        public string Message { get; set; } = string.Empty;
    }

    public sealed record ChatMenuItemDto(
        int Id,
        string ItemName,
        decimal Price,
        string? Description,
        string? ImageUrl
    );

    public sealed record ChatResponse(
        string Reply,
        IReadOnlyList<ChatMenuItemDto> Items
    );
}