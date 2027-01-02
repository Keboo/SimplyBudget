using System.Data;

using Azure;
using Azure.Identity;

using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using SimplyBudgetShared.Data;
using SimplyBudgetShared.Utilities;

using SimplyBudgetWeb.Data;
using SimplyBudgetWeb.Services;

namespace SimplyBudgetWeb.Controllers;

[ApiController]
[Route("api/receipts")]
public class ReceiptsController(
    BudgetWebContext context,
    IReceiptImageStore imageStore,
    IReceiptAnalyzer analyzer,
    ILogger<ReceiptsController> logger,
    IBudgetMonthDataCache? budgetMonthDataCache = null,
    IBudgetMonthUpdateNotifier? budgetMonthUpdateNotifier = null) : ControllerBase
{
    private const long MaximumImageBytes = 15 * 1024 * 1024;
    private static readonly Dictionary<string, string> SupportedImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".webp"] = "image/webp",
    };
    private readonly IBudgetMonthDataCache monthDataCache = budgetMonthDataCache ?? NullBudgetMonthDataCache.Instance;
    private readonly IBudgetMonthUpdateNotifier monthUpdates = budgetMonthUpdateNotifier ?? NullBudgetMonthUpdateNotifier.Instance;

    [HttpGet]
    public async Task<ReceiptDto[]> GetAll()
    {
        var receipts = await context.Receipts
            .Include(x => x.LineItems)
            .OrderByDescending(x => x.UploadedAtUtc)
            .ToListAsync();
        var linkedIds = await context.ReceiptExpenseLinks.Select(x => x.ReceiptId).ToHashSetAsync();
        return receipts.Select(receipt => ReceiptMapper.ToDto(receipt) with { IsLinked = linkedIds.Contains(receipt.Id) }).ToArray();
    }

    [HttpGet("matches")]
    public async Task<ActionResult<ReceiptDto[]>> FindMatches([FromQuery] int amount, [FromQuery] DateTime date)
    {
        if (amount <= 0)
            return BadRequest("Amount must be greater than zero.");

        var start = ReceiptMatchWindow.Start(date);
        var end = ReceiptMatchWindow.End(date);
        var linkedReceiptIds = context.ReceiptExpenseLinks.Select(x => x.ReceiptId);
        var matches = await context.Receipts
            .Include(x => x.LineItems)
            .Where(x =>
                x.TotalAmountCents == amount &&
                x.TransactionDate >= start &&
                x.TransactionDate <= end &&
                !linkedReceiptIds.Contains(x.Id))
            .ToListAsync();

        return matches
            .OrderBy(x => Math.Abs((x.TransactionDate!.Value.Date - date.Date).Days))
            .ThenByDescending(x => x.UploadedAtUtc)
            .Select(ReceiptMapper.ToDto)
            .ToArray();
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<ReceiptDto>> GetById(int id)
    {
        var receipt = await context.Receipts
            .Include(x => x.LineItems)
            .FirstOrDefaultAsync(x => x.Id == id);
        return receipt is null ? NotFound() : ReceiptMapper.ToDto(receipt) with
        {
            IsLinked = await context.ReceiptExpenseLinks.AnyAsync(x => x.ReceiptId == id),
        };
    }

    [HttpGet("{id:int}/image")]
    public async Task<IActionResult> GetImage(int id, CancellationToken cancellationToken)
    {
        var receipt = await context.Receipts
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (receipt is null)
            return NotFound();
        if (receipt.IsExpenseNote || string.IsNullOrEmpty(receipt.BlobName))
            return NotFound("This expense note has no image.");

        try
        {
            var stream = await imageStore.OpenReadAsync(receipt.BlobName, cancellationToken);
            return File(stream, receipt.ContentType, enableRangeProcessing: true);
        }
        catch (ReceiptIntegrationNotConfiguredException exception)
        {
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: exception.Message);
        }
        catch (RequestFailedException exception) when (exception.Status == StatusCodes.Status404NotFound)
        {
            logger.LogWarning(exception, "Receipt image blob {BlobName} was not found.", receipt.BlobName);
            return NotFound("Receipt image not found.");
        }
        catch (RequestFailedException exception)
        {
            logger.LogError(exception, "Receipt image storage request failed for receipt {ReceiptId}.", receipt.Id);
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "Receipt storage is unavailable.");
        }
        catch (AuthenticationFailedException exception)
        {
            logger.LogError(exception, "Receipt image storage authentication failed for receipt {ReceiptId}.", receipt.Id);
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "Receipt storage access is unavailable.");
        }
    }

    [HttpPost("notes")]
    public async Task<ActionResult<ReceiptDto>> CreateExpenseNote([FromBody] CreateExpenseNoteRequest request)
    {
        if (request.Date is null || request.Date.Value == default)
            return BadRequest("A valid date is required.");
        if (string.IsNullOrWhiteSpace(request.Description) || request.Description.Trim().Length > 500)
            return BadRequest("A description of 500 characters or fewer is required.");
        if (request.AmountCents is not > 0)
            return BadRequest("Amount must be greater than zero.");

        var expenseNote = new Receipt
        {
            BlobName = null,
            FileName = "Expense note",
            Description = request.Description.Trim(),
            TransactionDate = request.Date.Value.Date,
            TotalAmountCents = request.AmountCents,
            ProcessingStatus = "reviewed",
            IsExpenseNote = true,
        };
        context.Receipts.Add(expenseNote);
        await context.SaveChangesAsync();
        monthDataCache.InvalidateMonths(ReceiptMatchWindow.AffectedMonths(expenseNote.TransactionDate));
        return CreatedAtAction(nameof(GetById), new { id = expenseNote.Id }, ReceiptMapper.ToDto(expenseNote));
    }

    [HttpPost("detect-corners")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaximumImageBytes + 1024 * 1024)]
    public async Task<ActionResult<ReceiptCornerDetectionDto>> DetectCorners(
        [FromForm] IFormFile? image,
        [FromServices] IReceiptCornerDetector cornerDetector,
        CancellationToken cancellationToken)
    {
        if (image is null || image.Length == 0)
            return BadRequest("An image is required.");
        if (image.Length > MaximumImageBytes)
            return BadRequest("Receipt images must be 15 MB or smaller.");
        if (!SupportedImageTypes.TryGetValue(Path.GetExtension(image.FileName), out var contentType) ||
            !string.Equals(image.ContentType, contentType, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest("Upload a JPEG, PNG, or WebP receipt image.");
        }

        await using var buffer = new MemoryStream((int)image.Length);
        await image.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        if (!HasExpectedImageSignature(bytes, contentType))
            return BadRequest("The uploaded file does not contain a valid image.");

        try
        {
            return new ReceiptCornerDetectionDto(await cornerDetector.DetectAsync(bytes, contentType, cancellationToken));
        }
        catch (ReceiptIntegrationNotConfiguredException exception)
        {
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: exception.Message);
        }
        catch (AuthenticationFailedException exception)
        {
            logger.LogWarning(exception, "Receipt corner detection could not authenticate.");
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "Automatic receipt cropping is unavailable.");
        }
        catch (ReceiptCornerDetectionFailedException exception)
        {
            logger.LogWarning(exception, "Receipt corner detection failed.");
            return Problem(statusCode: StatusCodes.Status502BadGateway, detail: "Automatic receipt cropping failed. Adjust the corners manually.");
        }
    }

    [HttpPost]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaximumImageBytes + 1024 * 1024)]
    public async Task<ActionResult<ReceiptDto>> Upload(
        [FromForm] IFormFile? image,
        CancellationToken cancellationToken,
        [FromForm] string? imageGeometry = null,
        [FromForm] string? description = null)
    {
        if (image is null || image.Length == 0)
            return BadRequest("An image is required.");
        if (image.Length > MaximumImageBytes)
            return BadRequest("Receipt images must be 15 MB or smaller.");
        if (description?.Length > 500)
            return BadRequest("Description must be 500 characters or fewer.");

        var extension = Path.GetExtension(image.FileName);
        var fileName = Path.GetFileName(image.FileName);
        if (fileName.Length > 255)
            return BadRequest("Receipt file names must be 255 characters or fewer.");
        if (!SupportedImageTypes.TryGetValue(extension, out var contentType) ||
            !string.Equals(image.ContentType, contentType, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest("Upload a JPEG, PNG, or WebP receipt image.");
        }

        ReceiptImageGeometry? geometry = null;
        if (imageGeometry is not null && !ReceiptImageGeometry.TryParse(imageGeometry, out geometry))
            return BadRequest("Invalid receipt corners. Use four clockwise, convex corners within the image.");

        await using var buffer = new MemoryStream((int)image.Length);
        await image.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        if (!HasExpectedImageSignature(bytes, contentType))
            return BadRequest("The uploaded file does not contain a valid image.");

        string blobName;
        try
        {
            await using var uploadStream = new MemoryStream(bytes, writable: false);
            blobName = await imageStore.UploadAsync(
                fileName,
                contentType,
                uploadStream,
                cancellationToken);
        }
        catch (ReceiptIntegrationNotConfiguredException exception)
        {
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: exception.Message);
        }
        catch (RequestFailedException exception)
        {
            logger.LogError(exception, "Receipt image upload failed.");
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "Receipt storage is unavailable.");
        }
        catch (AuthenticationFailedException exception)
        {
            logger.LogError(exception, "Receipt image upload could not authenticate to storage.");
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "Receipt storage access is unavailable.");
        }

        var receipt = new Receipt
        {
            BlobName = blobName,
            FileName = fileName,
            ContentType = contentType,
            Description = Normalize(description),
            ImageGeometryJson = geometry?.ToJson(),
            ProcessingStatus = "processing",
        };
        context.Receipts.Add(receipt);
        await context.SaveChangesAsync(cancellationToken);

        ReceiptExtraction? extraction = null;
        string? processingMessage = null;
        try
        {
            extraction = await analyzer.AnalyzeAsync(bytes, contentType, receipt.Description, cancellationToken);
            processingMessage = extraction.TotalAmountCents is null
                ? "Review the receipt details; the total was not recognized."
                : null;
        }
        catch (ReceiptIntegrationNotConfiguredException exception)
        {
            processingMessage = exception.Message;
        }
        catch (Exception exception) when (exception is RequestFailedException or FoundryReceiptRequestException)
        {
            logger.LogWarning(exception, "Receipt extraction failed for receipt {ReceiptId}.", receipt.Id);
            processingMessage = "Automatic extraction failed. Enter or correct the receipt details.";
        }
        catch (AuthenticationFailedException exception)
        {
            logger.LogWarning(exception, "Receipt extraction could not authenticate for receipt {ReceiptId}.", receipt.Id);
            processingMessage = "Automatic extraction is unavailable. Enter or correct the receipt details.";
        }
        catch (InvalidDataException exception)
        {
            logger.LogWarning(exception, "Receipt extraction returned invalid amounts for receipt {ReceiptId}.", receipt.Id);
            processingMessage = "Automatic extraction returned invalid values. Enter or correct the receipt details.";
        }

        return await context.Database.CreateExecutionStrategy().ExecuteAsync<ActionResult<ReceiptDto>>(async () =>
        {
            // Serialize the status check and extraction save with manual corrections and deletion.
            await using var transaction = await context.Database.BeginTransactionAsync(
                IsolationLevel.Serializable, cancellationToken);
            context.ChangeTracker.Clear();
            var analyzedReceipt = await context.Receipts
                .AsTracking()
                .Include(x => x.LineItems)
                .FirstOrDefaultAsync(x => x.Id == receipt.Id, cancellationToken);
            if (analyzedReceipt is null)
                return NotFound("The receipt was deleted while analysis was running.");
            if (analyzedReceipt.ProcessingStatus == "processing")
            {
                if (extraction is not null)
                {
                    analyzedReceipt.MerchantName = extraction.MerchantName;
                    analyzedReceipt.TransactionDate = extraction.TransactionDate?.Date;
                    analyzedReceipt.TotalAmountCents = extraction.TotalAmountCents;
                    analyzedReceipt.LineItems = extraction.LineItems
                        .Select(x => new ReceiptLineItem { Description = x.Description, AmountCents = x.AmountCents })
                        .ToList();
                }
                analyzedReceipt.ProcessingStatus = "needs-review";
                analyzedReceipt.ProcessingMessage = processingMessage;
                await context.SaveChangesAsync(cancellationToken);
            }
            var isLinked = await context.ReceiptExpenseLinks.AnyAsync(x => x.ReceiptId == receipt.Id, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            monthDataCache.InvalidateMonths(ReceiptMatchWindow.AffectedMonths(analyzedReceipt.TransactionDate));
            return CreatedAtAction(nameof(GetById), new { id = receipt.Id }, ReceiptMapper.ToDto(analyzedReceipt) with
            {
                IsLinked = isLinked,
            });
        });
    }

    [HttpPut("{id:int}")]
    public async Task<ActionResult<ReceiptDto>> Update(int id, [FromBody] ReceiptUpdateRequest request)
    {
        var receipt = await context.Receipts
            .AsTracking()
            .Include(x => x.LineItems)
            .FirstOrDefaultAsync(x => x.Id == id);
        if (receipt is null)
            return NotFound();
        if (request.MerchantName?.Length > 300)
            return BadRequest("Merchant name must be 300 characters or fewer.");
        if (request.Description?.Length > 500)
            return BadRequest("Description must be 500 characters or fewer.");
        if (request.Notes?.Length > 10000)
            return BadRequest("Notes must be 10,000 characters or fewer.");
        if (request.LineItems is null ||
            request.LineItems.Length > 200 ||
            request.LineItems.Any(x =>
                string.IsNullOrWhiteSpace(x.Description) ||
                x.Description.Length > 500 ||
                x.AmountCents <= 0))
        {
            return BadRequest("Receipt line items must have a description and a positive amount.");
        }
        if (request.TotalAmountCents is <= 0)
            return BadRequest("Receipt total must be greater than zero.");
        if (receipt.IsExpenseNote &&
            (string.IsNullOrWhiteSpace(request.Description) ||
             request.TransactionDate is null || request.TransactionDate.Value == default ||
             request.TotalAmountCents is not > 0))
            return BadRequest("Expense notes require a description, date, and positive amount.");
        if (request.UpdateImageGeometry && request.ImageGeometry is { } geometry && !geometry.IsValid())
            return BadRequest("Invalid receipt corners. Use four clockwise, convex corners within the image.");

        var linkedExpenseDate = await context.ReceiptExpenseLinks
            .Where(x => x.ReceiptId == id)
            .Select(x => (DateTime?)x.ExpenseCategoryItem!.Date)
            .FirstOrDefaultAsync();
        var previousTransactionDate = receipt.TransactionDate;

        receipt.MerchantName = Normalize(request.MerchantName);
        receipt.Description = Normalize(request.Description);
        receipt.TransactionDate = request.TransactionDate?.Date;
        receipt.TotalAmountCents = request.TotalAmountCents;
        receipt.Notes = Normalize(request.Notes);
        if (request.UpdateImageGeometry)
            receipt.ImageGeometryJson = request.ImageGeometry?.ToJson();
        receipt.ProcessingStatus = "reviewed";
        receipt.ProcessingMessage = null;
        context.ReceiptLineItems.RemoveRange(receipt.LineItems);
        receipt.LineItems = request.LineItems
            .Select(x => new ReceiptLineItem
            {
                Description = x.Description.Trim(),
                AmountCents = x.AmountCents,
            })
            .ToList();
        await context.SaveChangesAsync();
        monthDataCache.InvalidateMonths(
            ReceiptMatchWindow.AffectedMonths(previousTransactionDate)
                .Concat(ReceiptMatchWindow.AffectedMonths(receipt.TransactionDate))
                .Concat(linkedExpenseDate.HasValue ? [linkedExpenseDate.Value] : []));
        if (linkedExpenseDate.HasValue)
        {
            await monthUpdates.NotifyMonthUpdated(linkedExpenseDate.Value);
        }
        return ReceiptMapper.ToDto(receipt) with { IsLinked = linkedExpenseDate.HasValue };
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken cancellationToken)
    {
        var receipt = await context.Receipts.AsTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (receipt is null)
            return NotFound();

        try
        {
            if (!receipt.IsExpenseNote && !string.IsNullOrEmpty(receipt.BlobName))
                await imageStore.DeleteAsync(receipt.BlobName, cancellationToken);
        }
        catch (ReceiptIntegrationNotConfiguredException exception)
        {
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: exception.Message);
        }
        catch (RequestFailedException exception)
        {
            logger.LogWarning(exception, "Receipt image deletion failed for receipt {ReceiptId}.", id);
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "Receipt storage is unavailable. The receipt was not deleted.");
        }
        catch (AuthenticationFailedException exception)
        {
            logger.LogWarning(exception, "Receipt image deletion could not authenticate for receipt {ReceiptId}.", id);
            return Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "Receipt storage access is unavailable. The receipt was not deleted.");
        }

        // Once storage deletion succeeds, finish even if the request is canceled. Read links
        // inside the transaction so links added during storage deletion are also invalidated.
        DateTime[]? changedMonths = null;
        DateTime[] matchMonths = [];
        await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync(
                IsolationLevel.Serializable, CancellationToken.None);
            context.ChangeTracker.Clear();
            var currentReceipt = await context.Receipts.AsTracking()
                .FirstOrDefaultAsync(x => x.Id == id, CancellationToken.None);
            if (currentReceipt is null)
                return;

            var expenseDates = await context.ReceiptExpenseLinks
                .Where(x => x.ReceiptId == id)
                .Select(x => x.ExpenseCategoryItem!.Date)
                .ToListAsync(CancellationToken.None);
            changedMonths = expenseDates
                .Concat(currentReceipt.TransactionDate.HasValue ? [currentReceipt.TransactionDate.Value] : [])
                .Select(x => x.StartOfMonth())
                .Distinct()
                .ToArray();
            matchMonths = ReceiptMatchWindow.AffectedMonths(currentReceipt.TransactionDate);

            // The receipt's dependents cascade; expense items and their details are principals.
            context.Receipts.Remove(currentReceipt);
            await context.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        });
        if (changedMonths is null)
            return NotFound();
        monthDataCache.InvalidateMonths(changedMonths.Concat(matchMonths));
        await monthUpdates.NotifyMonthsUpdated(changedMonths, CancellationToken.None);
        return NoContent();
    }

    private static bool HasExpectedImageSignature(byte[] bytes, string contentType)
        => contentType switch
        {
            "image/jpeg" => bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff,
            "image/png" => bytes.Length >= 8 &&
                bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }),
            "image/webp" => bytes.Length >= 12 &&
                bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
                bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8),
            _ => false,
        };

    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public record ReceiptCornerDetectionDto(ReceiptImageGeometry? Geometry);

public record CreateExpenseNoteRequest(DateTime? Date, string? Description, int? AmountCents);

public record ReceiptLineItemUpdateRequest(string Description, int AmountCents);

public record ReceiptUpdateRequest(
    string? MerchantName,
    DateTime? TransactionDate,
    int? TotalAmountCents,
    string? Notes,
    ReceiptLineItemUpdateRequest[] LineItems,
    ReceiptImageGeometry? ImageGeometry = null,
    bool UpdateImageGeometry = false,
    string? Description = null);