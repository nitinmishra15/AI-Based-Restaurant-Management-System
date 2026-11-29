using Microsoft.AspNetCore.Mvc;
using RestaurantManagement.Api.DTOs;
using RestaurantManagement.Api.Services;

namespace RestaurantManagement.Api.Controllers
{
    [ApiController]
    [Route("api/chat")]
    public sealed class ChatController : ControllerBase
    {
        private readonly IMenuChatService _chatService;
        private readonly ILogger<ChatController> _logger;

        public ChatController(
            IMenuChatService chatService,
            ILogger<ChatController> logger)
        {
            _chatService = chatService;
            _logger = logger;
        }

        [HttpPost]
        public async Task<ActionResult<ChatResponse>> Post(
            [FromBody] ChatRequest request,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.Message))
            {
                return BadRequest(new { message = "Please enter a question." });
            }

            try
            {
                var response = await _chatService.AskAsync(
                    request.Message.Trim(),
                    cancellationToken
                );

                return Ok(response);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Chat menu search failed.");

                return StatusCode(
                    StatusCodes.Status500InternalServerError,
                    new { message = "The menu search failed. Please try again." }
                );
            }
        }
    }
}