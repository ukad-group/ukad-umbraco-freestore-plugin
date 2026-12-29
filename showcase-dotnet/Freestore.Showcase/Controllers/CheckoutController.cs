using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Freestore.Showcase.Models.Configuration;
using Freestore.Showcase.Models.DTOs;
using Freestore.Showcase.Models.ViewModels;
using Freestore.Showcase.Services;

namespace Freestore.Showcase.Controllers;

public class CheckoutController : Controller
{
    private readonly ILogger<CheckoutController> _logger;
    private readonly IFreestoreApiClient _apiClient;
    private readonly ShowcaseSettings _settings;

    /// <summary>
    /// D04: this storefront has no real payment step, so "paid" is a fiction. It is only told in
    /// Development and only when <c>Checkout:DemoAutoPay</c> is on (appsettings.Development.json
    /// switches it on for <c>dotnet run</c>). Anywhere else the order is created and left unpaid,
    /// instead of quietly turning into a sale nobody paid for.
    /// </summary>
    private readonly bool _demoAutoPay;

    public CheckoutController(
        ILogger<CheckoutController> logger,
        IFreestoreApiClient apiClient,
        IOptions<ShowcaseSettings> settings,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        _logger = logger;
        _apiClient = apiClient;
        _settings = settings.Value;
        _demoAutoPay = environment.IsDevelopment() && configuration.GetValue("Checkout:DemoAutoPay", false);
    }

    // GET: /Checkout
    public async Task<IActionResult> Index()
    {
        try
        {
            var sessionId = GetSessionId();
            if (string.IsNullOrEmpty(sessionId))
            {
                return RedirectToAction("Index", "Cart");
            }

            var cart = await _apiClient.GetCartAsync(sessionId);
            if (cart == null || cart.Items.Count == 0)
            {
                TempData["ErrorMessage"] = "Your cart is empty";
                return RedirectToAction("Index", "Cart");
            }

            var viewModel = new CheckoutViewModel
            {
                Cart = cart,
                CurrencySymbol = _settings.CurrencySymbol
            };

            return View(viewModel);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading checkout");
            return RedirectToAction("Index", "Cart");
        }
    }

    // POST: /Checkout/Complete
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Complete(CheckoutViewModel model)
    {
        if (!ModelState.IsValid)
        {
            var sessionId = GetSessionId();
            if (!string.IsNullOrEmpty(sessionId))
            {
                model.Cart = await _apiClient.GetCartAsync(sessionId) ?? new CartDto();
            }
            model.CurrencySymbol = _settings.CurrencySymbol;
            return View("Index", model);
        }

        try
        {
            var sessionId = GetSessionId();
            if (string.IsNullOrEmpty(sessionId))
            {
                return RedirectToAction("Index", "Cart");
            }

            var cart = await _apiClient.GetCartAsync(sessionId);
            if (cart == null || cart.Items.Count == 0)
            {
                TempData["ErrorMessage"] = "Your cart is empty";
                return RedirectToAction("Index", "Cart");
            }

            // Create order request
            var orderRequest = new CreateOrderRequest
            {
                SessionId = sessionId,
                Customer = new CustomerInfoDto
                {
                    FullName = model.FullName,
                    Email = model.Email,
                    Phone = model.Phone
                },
                ShippingAddress = new AddressDto
                {
                    Street = model.Street,
                    Street2 = model.Street2,
                    City = model.City,
                    State = model.State,
                    PostalCode = model.PostalCode,
                    Country = model.Country
                },
                Items = cart.Items.Select(item => new OrderItemRequest
                {
                    ProductId = item.ProductId,
                    Quantity = item.Quantity,
                    UnitPrice = item.UnitPrice
                }).ToList()
            };

            // Create order
            var order = await _apiClient.CreateOrderAsync(orderRequest);

            if (_demoAutoPay)
            {
                // Simulate payment processing delay
                await Task.Delay(1000);

                // Fake payment - automatically mark as paid
                try
                {
                    order = await _apiClient.UpdateOrderStatusAsync(order.Id, "paid", "Payment processed (fake)");
                }
                catch (HttpRequestException httpEx) when (httpEx.StatusCode == System.Net.HttpStatusCode.BadRequest)
                {
                    // Stock validation failed - extract the error message
                    var errorMessage = httpEx.Message;
                    if (errorMessage.Contains("Insufficient stock"))
                    {
                        // Extract the clean error message
                        var startIndex = errorMessage.IndexOf("Insufficient stock");
                        if (startIndex >= 0)
                        {
                            errorMessage = errorMessage.Substring(startIndex);
                            // Remove any trailing JSON artifacts
                            var endIndex = errorMessage.IndexOf("\",");
                            if (endIndex > 0)
                            {
                                errorMessage = errorMessage.Substring(0, endIndex);
                            }
                        }
                    }

                    _logger.LogWarning("Stock validation failed during checkout: {Error}", errorMessage);

                    // Provide helpful error message that explains what happened
                    var friendlyMessage = errorMessage.Contains("Insufficient stock")
                        ? $"We're sorry, but {errorMessage.Replace("Insufficient stock for ", "").Split('.')[0]} went out of stock while you were completing your order."
                        : errorMessage;

                    TempData["ErrorMessage"] = $"{friendlyMessage} Your cart has been preserved. Please review and adjust quantities below.";

                    // Redirect back to cart with error message
                    return RedirectToAction("Index", "Cart");
                }
            }
            else
            {
                _logger.LogWarning(
                    "Order {OrderId} left unpaid: this storefront has no real payment step and demo auto-pay is off (Development with Checkout:DemoAutoPay=true turns it on)",
                    order.Id);
            }

            // Generate fake tracking number
            if (string.IsNullOrEmpty(order.TrackingNumber))
            {
                var trackingNumber = $"TRACK-{order.Id.Substring(0, Math.Min(8, order.Id.Length)).ToUpper()}";
                // Note: In a real implementation, you'd update the order with tracking number
                order.TrackingNumber = trackingNumber;
            }

            // Clear session
            HttpContext.Session.Remove("CartSessionId");

            return RedirectToAction(nameof(Confirmation), new { orderId = order.Id });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error completing checkout");
            TempData["ErrorMessage"] = "An error occurred while processing your order. Please try again.";

            var currentSessionId = GetSessionId();
            if (!string.IsNullOrEmpty(currentSessionId))
            {
                model.Cart = await _apiClient.GetCartAsync(currentSessionId) ?? new CartDto();
            }
            model.CurrencySymbol = _settings.CurrencySymbol;
            return View("Index", model);
        }
    }

    // GET: /Checkout/Confirmation/5
    public async Task<IActionResult> Confirmation(string orderId)
    {
        try
        {
            var order = await _apiClient.GetOrderByIdAsync(orderId);
            if (order == null)
            {
                return NotFound();
            }

            var viewModel = new OrderConfirmationViewModel
            {
                Order = order,
                CurrencySymbol = _settings.CurrencySymbol
            };

            return View(viewModel);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading order confirmation");
            return NotFound();
        }
    }

    private string? GetSessionId()
    {
        return HttpContext.Session.GetString("CartSessionId");
    }
}
