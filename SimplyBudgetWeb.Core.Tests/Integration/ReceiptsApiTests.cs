using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

using Azure;
using Azure.Identity;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using SimplyBudgetShared.Data;

using SimplyBudgetWeb.Controllers;
using SimplyBudgetWeb.Data;
using SimplyBudgetWeb.Services;

namespace SimplyBudgetWeb.Core.Tests.Integration;

public class ReceiptsApiTests
{
    private const string GeometryJson = """{"version":1,"corners":[{"x":0.15,"y":0.1},{"x":0.9,"y":0.2},{"x":0.8,"y":0.95},{"x":0.05,"y":0.85}]}""";
    private static readonly byte[] JpegBytes = [0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10, 0x4a, 0x46, 0x49, 0x46];
    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x00];

    private static async Task<(ReceiptsApiFactory Factory, HttpClient Client)> CreateAsync()
    {
        var factory = new ReceiptsApiFactory();
        await factory.EnsureDatabaseAsync();
        return (factory, factory.CreateClient());
    }

    [Test]
    [Arguments("missing-date")]
    [Arguments("missing-description")]
    [Arguments("missing-amount")]
    [Arguments("invalid-date")]
    [Arguments("empty-description")]
    [Arguments("too-long-description")]
    [Arguments("zero-amount")]
    public async Task CreateExpenseNote_RejectsMissingOrInvalidRequiredFields(string invalidField)
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        object request = invalidField switch
        {
            "missing-date" => new { description = "Lunch", amountCents = 1250 },
            "missing-description" => new { date = "2026-03-04", amountCents = 1250 },
            "missing-amount" => new { date = "2026-03-04", description = "Lunch" },
            "invalid-date" => new { date = "not-a-date", description = "Lunch", amountCents = 1250 },
            "empty-description" => new { date = "2026-03-04", description = " ", amountCents = 1250 },
            "too-long-description" => new { date = "2026-03-04", description = new string('x', 501), amountCents = 1250 },
            "zero-amount" => new { date = "2026-03-04", description = "Lunch", amountCents = 0 },
            _ => throw new ArgumentOutOfRangeException(nameof(invalidField)),
        };
        var response = await client.PostAsJsonAsync("/api/receipts/notes", request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BudgetWebContext>();
        await Assert.That(await db.Receipts.CountAsync()).IsEqualTo(0);
        await Assert.That(factory.ImageStore.Blobs.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ExpenseNote_MatchesAndProcessesAsSupplementalInformationWithoutAnImage()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        var create = await client.PostAsJsonAsync("/api/receipts/notes", new CreateExpenseNoteRequest(
            new DateTime(2026, 3, 4), "  Team lunch  ", 1250));
        await Assert.That(create.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var note = (await create.Content.ReadFromJsonAsync<ReceiptDto>())!;
        await Assert.That(note.IsExpenseNote).IsTrue();
        await Assert.That(note.Description).IsEqualTo("Team lunch");
        await Assert.That(note.TransactionDate).IsEqualTo(new DateTime(2026, 3, 4));
        await Assert.That(note.TotalAmountCents).IsEqualTo(1250);
        await Assert.That(note.LineItems).IsEmpty();
        await Assert.That(factory.ImageStore.Blobs.Count).IsEqualTo(0);
        await Assert.That(factory.Analyzer.Started.Task.IsCompleted).IsFalse();
        await Assert.That((await client.GetAsync($"/api/receipts/{note.Id}/image")).StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        int categoryId;
        int pendingId;
        string version;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BudgetWebContext>();
            var category = new ExpenseCategory { Name = "Dining", CurrentBalance = 10000 };
            var pending = new PendingExpense { Date = new DateTime(2026, 3, 9), Description = "Lunch charge", Amount = 1250, IsDebit = true };
            db.ExpenseCategories.Add(category);
            db.PendingExpenses.Add(pending);
            db.Receipts.Add(new Receipt { FileName = "receipt.jpg", BlobName = "receipt.jpg", TransactionDate = new DateTime(2026, 3, 4), TotalAmountCents = 1250 });
            await db.SaveChangesAsync();
            categoryId = category.ID;
            pendingId = pending.ID;
            version = Convert.ToBase64String(pending.Version);
        }
        var matches = (await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts/matches?amount=1250&date=2026-03-09"))!;
        await Assert.That(matches.Length).IsEqualTo(2);
        await Assert.That(matches.Any(x => x.Id == note.Id && x.IsExpenseNote)).IsTrue();
        var pendingList = (await client.GetFromJsonAsync<PendingExpenseDto[]>("/api/pending-expenses?month=2026-03-01"))!;
        await Assert.That(pendingList.Single().HasMatchingExpenseNote).IsTrue();
        await Assert.That(pendingList.Single().HasMatchingReceipt).IsTrue();
        var pendingById = (await client.GetFromJsonAsync<PendingExpenseDto>($"/api/pending-expenses/{pendingId}"))!;
        await Assert.That(pendingById.HasMatchingExpenseNote).IsTrue();
        await Assert.That(pendingById.HasMatchingReceipt).IsTrue();
        var updatePending = await client.PutAsJsonAsync($"/api/pending-expenses/{pendingId}",
            new PendingExpenseUpdateRequest(null, "Context", version));
        await Assert.That(updatePending.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var updatedPending = (await updatePending.Content.ReadFromJsonAsync<PendingExpenseDto>())!;
        await Assert.That(updatedPending.HasMatchingExpenseNote).IsTrue();
        await Assert.That(updatedPending.HasMatchingReceipt).IsTrue();
        version = updatedPending.Version;

        var invalidUpdate = await client.PutAsJsonAsync($"/api/receipts/{note.Id}", new ReceiptUpdateRequest(null, null, null, null, []));
        await Assert.That(invalidUpdate.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var conversion = await client.PostAsJsonAsync($"/api/pending-expenses/{pendingId}/convert", new ConvertPendingExpenseRequest(
            "Team lunch", new DateTime(2026, 3, 9), [new ConvertPendingExpenseItemRequest(categoryId, 1250)], version, ReceiptId: note.Id));
        await Assert.That(conversion.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var history = (await client.GetFromJsonAsync<HistoryItemDto[]>("/api/history?month=2026-03-01"))!;
        await Assert.That(history.Single().Receipt!.IsExpenseNote).IsTrue();
        await Assert.That(history.Single().Receipt!.Description).IsEqualTo("Team lunch");
        await Assert.That(history.Single().Receipt!.IsLinked).IsTrue();
        await Assert.That((await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts/matches?amount=1250&date=2026-03-09"))!.Length).IsEqualTo(1);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BudgetWebContext>();
            db.PendingExpenses.Add(new PendingExpense { Date = new DateTime(2026, 3, 9), Description = "Another lunch", Amount = 1250, IsDebit = true });
            await db.SaveChangesAsync();
        }
        var afterConversion = (await client.GetFromJsonAsync<PendingExpenseDto[]>("/api/pending-expenses?month=2026-03-01"))!.Single();
        await Assert.That(afterConversion.HasMatchingExpenseNote).IsFalse();
        await Assert.That(afterConversion.HasMatchingReceipt).IsTrue();
        await Assert.That((await client.DeleteAsync($"/api/history/{history.Single().Id}")).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        var afterUnlink = (await client.GetFromJsonAsync<PendingExpenseDto[]>("/api/pending-expenses?month=2026-03-01"))!.Single();
        await Assert.That(afterUnlink.HasMatchingExpenseNote).IsTrue();
        await Assert.That((await client.DeleteAsync($"/api/receipts/{note.Id}")).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(factory.ImageStore.Blobs.Count).IsEqualTo(0);
        var afterDelete = (await client.GetFromJsonAsync<PendingExpenseDto[]>("/api/pending-expenses?month=2026-03-01"))!.Single();
        await Assert.That(afterDelete.HasMatchingExpenseNote).IsFalse();
    }

    private static MultipartFormDataContent ImageForm(byte[] bytes, string fileName, string contentType, string field = "image")
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return new MultipartFormDataContent { { file, field, fileName } };
    }

    [Test]
    public async Task DetectCorners_ReturnsDetectedGeometryWithoutStoringTheImage()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        ReceiptImageGeometry.TryParse(GeometryJson, out var geometry);
        factory.CornerDetector.Result = geometry;

        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        var response = await client.PostAsync("/api/receipts/detect-corners", form);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<ReceiptCornerDetectionDto>();
        await Assert.That(result!.Geometry!.ToJson()).IsEqualTo(GeometryJson);
        await Assert.That(factory.CornerDetector.Calls.Single().Image).IsEquivalentTo(JpegBytes);
        await Assert.That(factory.CornerDetector.Calls.Single().ContentType).IsEqualTo("image/jpeg");
        await Assert.That(factory.ImageStore.Blobs.Count).IsEqualTo(0);
    }

    [Test]
    public async Task DetectCorners_MapsUnconfiguredAndFailedDetectionAndRejectsNonImages()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;

        factory.CornerDetector.Exception = new ReceiptIntegrationNotConfiguredException("Automatic receipt cropping is not configured.");
        using (var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg"))
        {
            var response = await client.PostAsync("/api/receipts/detect-corners", form);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
            await Assert.That(await response.Content.ReadAsStringAsync()).Contains("not configured");
        }

        factory.CornerDetector.Exception = new ReceiptCornerDetectionFailedException("bad output");
        using (var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg"))
        {
            var response = await client.PostAsync("/api/receipts/detect-corners", form);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        }

        using (var form = ImageForm([1, 2, 3, 4], "receipt.jpg", "image/jpeg"))
        {
            var response = await client.PostAsync("/api/receipts/detect-corners", form);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        }
        await Assert.That(factory.CornerDetector.Calls.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Upload_SendsDescriptionWithImageToFoundryAndPersistsExtractedDetails()
    {
        using var foundry = new RecordingFoundryHandler(HttpStatusCode.OK, """
            {"merchantName":"Corner Cafe","transactionDate":"2026-03-04","totalAmountCents":1250,
             "lineItems":[{"description":"Latte","amountCents":450}]}
            """);
        using var factory = new ReceiptsApiFactory { FoundryHandler = foundry };
        await factory.EnsureDatabaseAsync();
        using var client = factory.CreateClient();
        using var form = ImageForm(PngBytes, "scan.png", "image/png");
        const string description = "Lunch with \"Team A\"\nClient meeting";
        form.Add(new StringContent($"  {description}  "), "description");

        using var response = await client.PostAsync("/api/receipts", form);

        var body = JsonNode.Parse(foundry.Bodies.Single())!;
        await Assert.That(body["model"]!.GetValue<string>()).IsEqualTo("test-receipts");
        var messages = body["messages"]!;
        await Assert.That(messages[1]!["role"]!.GetValue<string>()).IsEqualTo("user");
        var content = messages[1]!["content"]!;
        await Assert.That(content[0]!["text"]!.GetValue<string>()).EndsWith($"\n{description}");
        await Assert.That(content[1]!["image_url"]!["url"]!.GetValue<string>())
            .IsEqualTo($"data:image/png;base64,{Convert.ToBase64String(PngBytes)}");
        await Assert.That(body["response_format"]!["json_schema"]!["name"]!.GetValue<string>()).IsEqualTo("receipt_details");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var created = (await response.Content.ReadFromJsonAsync<ReceiptDto>())!;
        var saved = (await client.GetFromJsonAsync<ReceiptDto>($"/api/receipts/{created.Id}"))!;
        await Assert.That(saved.Description).IsEqualTo(description);
        await Assert.That(saved.MerchantName).IsEqualTo("Corner Cafe");
        await Assert.That(saved.TransactionDate).IsEqualTo(new DateTime(2026, 3, 4));
        await Assert.That(saved.TotalAmountCents).IsEqualTo(1250);
        await Assert.That(saved.LineItems.Single().Description).IsEqualTo("Latte");
        await Assert.That(saved.LineItems.Single().AmountCents).IsEqualTo(450);
    }

    [Test]
    [Arguments(null)]
    [Arguments("   ")]
    public async Task Upload_WithoutDescriptionDoesNotUseFoundryForExtraction(string? description)
    {
        using var foundry = new RecordingFoundryHandler(HttpStatusCode.OK, "");
        using var factory = new ReceiptsApiFactory { FoundryHandler = foundry };
        await factory.EnsureDatabaseAsync();
        using var client = factory.CreateClient();
        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        if (description is not null)
            form.Add(new StringContent(description), "description");

        using var response = await client.PostAsync("/api/receipts", form);

        await Assert.That(foundry.Bodies).IsEmpty();
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var saved = (await response.Content.ReadFromJsonAsync<ReceiptDto>())!;
        await Assert.That(saved.Description).IsNull();
        await Assert.That(saved.ProcessingMessage).IsEqualTo("Receipt extraction is not configured.");
    }

    [Test]
    [Arguments(HttpStatusCode.BadRequest, "", "Automatic extraction failed")]
    [Arguments(HttpStatusCode.OK, """{"merchantName":"Cafe","transactionDate":"bad-date","totalAmountCents":1250,"lineItems":[]}""",
        "Automatic extraction failed")]
    [Arguments(HttpStatusCode.OK, """{"merchantName":null,"transactionDate":null,"totalAmountCents":null,"lineItems":[]}""",
        "the total was not recognized")]
    public async Task Upload_KeepsReceiptForReviewWhenFoundryCannotExtractDetails(
        HttpStatusCode status, string modelOutput, string expectedMessage)
    {
        using var foundry = new RecordingFoundryHandler(status, modelOutput);
        using var factory = new ReceiptsApiFactory { FoundryHandler = foundry };
        await factory.EnsureDatabaseAsync();
        using var client = factory.CreateClient();
        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        form.Add(new StringContent("Client lunch"), "description");

        using var response = await client.PostAsync("/api/receipts", form);

        await Assert.That(foundry.Bodies.Count).IsEqualTo(1);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var saved = (await response.Content.ReadFromJsonAsync<ReceiptDto>())!;
        await Assert.That(saved.Description).IsEqualTo("Client lunch");
        await Assert.That(saved.TotalAmountCents).IsNull();
        await Assert.That(saved.ProcessingStatus).IsEqualTo("needs-review");
        await Assert.That(saved.ProcessingMessage).Contains(expectedMessage);
    }

    private sealed class RecordingFoundryHandler(HttpStatusCode status, string content) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(status)
            {
                Content = JsonContent.Create(new { choices = new[] { new { message = new { content } } } }),
            };
        }
    }

    [Test]
    public async Task Upload_StoresImageExtractsDetailsAndAllowsReviewFlow()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;

        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        form.Add(new StringContent(GeometryJson), "imageGeometry");
        form.Add(new StringContent("  Team lunch  "), "description");
        var response = await client.PostAsync("/api/receipts", form);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<ReceiptDto>();
        await Assert.That(created).IsNotNull();
        await Assert.That(created!.MerchantName).IsEqualTo("Corner Cafe");
        await Assert.That(created.Description).IsEqualTo("Team lunch");
        await Assert.That(created.TotalAmountCents).IsEqualTo(1250);
        await Assert.That(created.ProcessingStatus).IsEqualTo("needs-review");
        await Assert.That(created.ProcessingMessage).IsNull();
        await Assert.That(created.LineItems.Length).IsEqualTo(2);
        await Assert.That(created.ImageGeometry!.ToJson()).IsEqualTo(GeometryJson);
        await Assert.That(factory.ImageStore.Blobs.Single().Value).IsEquivalentTo(JpegBytes);

        var list = await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts");
        await Assert.That(list!.Single().Id).IsEqualTo(created.Id);
        await Assert.That(list!.Single().Description).IsEqualTo("Team lunch");
        await Assert.That(list!.Single().ImageGeometry!.ToJson()).IsEqualTo(GeometryJson);
        var reloaded = await client.GetFromJsonAsync<ReceiptDto>($"/api/receipts/{created.Id}");
        await Assert.That(reloaded!.ImageGeometry!.ToJson()).IsEqualTo(GeometryJson);
        await Assert.That(reloaded.Description).IsEqualTo("Team lunch");
        var matches = await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts/matches?amount=1250&date=2026-03-04");
        await Assert.That(matches!.Single().Description).IsEqualTo("Team lunch");

        var image = await client.GetAsync($"/api/receipts/{created.Id}/image");
        await Assert.That(image.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(image.Content.Headers.ContentType?.MediaType).IsEqualTo("image/jpeg");
        await Assert.That(await image.Content.ReadAsByteArrayAsync()).IsEquivalentTo(JpegBytes);

        var update = await client.PutAsJsonAsync($"/api/receipts/{created.Id}", new ReceiptUpdateRequest(
            "Fixed Cafe", new DateTime(2026, 3, 5), 1300, "note", [], Description: "  Updated lunch  "));
        await Assert.That(update.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var updated = await update.Content.ReadFromJsonAsync<ReceiptDto>();
        await Assert.That(updated!.MerchantName).IsEqualTo("Fixed Cafe");
        await Assert.That(updated.Description).IsEqualTo("Updated lunch");
        await Assert.That(updated.Notes).IsEqualTo("note");
        await Assert.That(updated.LineItems.Length).IsEqualTo(0);
        await Assert.That(updated.ImageGeometry!.ToJson()).IsEqualTo(GeometryJson);
        var persisted = await client.GetFromJsonAsync<ReceiptDto>($"/api/receipts/{created.Id}");
        await Assert.That(persisted!.ImageGeometry!.ToJson()).IsEqualTo(GeometryJson);
        await Assert.That(persisted.Description).IsEqualTo("Updated lunch");
        await Assert.That(factory.ImageStore.Blobs.Single().Value).IsEquivalentTo(JpegBytes);

        var adjustedGeometry = new ReceiptImageGeometry(1, [
            new(0.1, 0.1), new(0.9, 0.1), new(0.9, 0.9), new(0.1, 0.9),
        ]);
        var adjustment = await client.PutAsJsonAsync($"/api/receipts/{created.Id}", new
        {
            merchantName = updated.MerchantName,
            transactionDate = updated.TransactionDate,
            totalAmountCents = updated.TotalAmountCents,
            notes = updated.Notes,
            description = updated.Description,
            lineItems = updated.LineItems,
            imageGeometry = adjustedGeometry,
            updateImageGeometry = true,
        });
        await Assert.That(adjustment.StatusCode).IsEqualTo(HttpStatusCode.OK);
        persisted = await client.GetFromJsonAsync<ReceiptDto>($"/api/receipts/{created.Id}");
        await Assert.That(persisted!.ImageGeometry!.ToJson()).IsEqualTo(adjustedGeometry.ToJson());
        await Assert.That(factory.ImageStore.Blobs.Single().Value).IsEquivalentTo(JpegBytes);
    }

    [Test]
    public async Task Upload_AcceptsPng()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;

        using var form = ImageForm(PngBytes, "scan.png", "image/png");
        var response = await client.PostAsync("/api/receipts", form);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var receipt = await response.Content.ReadFromJsonAsync<ReceiptDto>();
        await Assert.That(receipt!.ImageGeometry).IsNull();
        await Assert.That(receipt.Description).IsNull();
    }

    [Test]
    [Arguments(0)]
    [Arguments(500)]
    [Arguments(501)]
    public async Task Upload_ValidatesDescriptionBeforeStoringImage(int length)
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        var description = length == 0 ? "   " : new string('x', length);
        form.Add(new StringContent(description), "description");
        var response = await client.PostAsync("/api/receipts", form);
        if (length > 500)
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That(await response.Content.ReadAsStringAsync()).Contains("500 characters");
            await Assert.That(factory.ImageStore.Blobs.Count).IsEqualTo(0);
            await Assert.That((await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts"))!.Length).IsEqualTo(0);
        }
        else
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
            var receipt = await response.Content.ReadFromJsonAsync<ReceiptDto>();
            await Assert.That(receipt!.Description).IsEqualTo(length == 0 ? null : description);
            var invalidUpdate = await client.PutAsJsonAsync($"/api/receipts/{receipt.Id}", new ReceiptUpdateRequest(
                receipt.MerchantName, receipt.TransactionDate, receipt.TotalAmountCents, null, [],
                Description: new string('x', 501)));
            await Assert.That(invalidUpdate.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            var reloaded = await client.GetFromJsonAsync<ReceiptDto>($"/api/receipts/{receipt.Id}");
            await Assert.That(reloaded!.Description).IsEqualTo(receipt.Description);
        }
    }

    [Test]
    [Arguments("""{"version":1,"corners":null}""")]
    [Arguments("""{"version":1,"corners":[null,null,null,null]}""")]
    [Arguments("""{"version":1,"corners":[]}""")]
    [Arguments("""{"version":2,"corners":[{"x":0,"y":0},{"x":1,"y":0},{"x":1,"y":1},{"x":0,"y":1}]}""")]
    [Arguments("""{"version":1,"corners":[{},{"x":1,"y":0},{"x":1,"y":1},{"x":0,"y":1}]}""")]
    [Arguments("""{"version":1,"corners":[{"x":0,"y":0},{"x":1,"y":1},{"x":1,"y":0},{"x":0,"y":1}]}""")]
    [Arguments("""{"version":1,"corners":[{"x":0,"y":0},{"x":0,"y":1},{"x":1,"y":1},{"x":1,"y":0}]}""")]
    [Arguments("""{"version":1,"corners":[{"x":0,"y":0},{"x":1,"y":0},{"x":0.2,"y":0.1},{"x":1,"y":1}]}""")]
    [Arguments("""{"version":1,"corners":[{"x":0,"y":0},{"x":0.001,"y":0},{"x":0.001,"y":1},{"x":0,"y":1}]}""")]
    [Arguments("""{"version":1,"corners":[{"x":-0.1,"y":0},{"x":1,"y":0},{"x":1,"y":1},{"x":0,"y":1}]}""")]
    [Arguments("""{"version":1,"corners":[{"x":1e999,"y":0},{"x":1,"y":0},{"x":1,"y":1},{"x":0,"y":1}]}""")]
    [Arguments("""{"version":1,"corners":[{"x":"NaN","y":0},{"x":1,"y":0},{"x":1,"y":1},{"x":0,"y":1}]}""")]
    [Arguments("{")]
    [Arguments("null")]
    public async Task Upload_RejectsMalformedGeometryBeforeStoringOriginal(string json)
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        form.Add(new StringContent(json), "imageGeometry");
        var response = await client.PostAsync("/api/receipts", form);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(factory.ImageStore.Blobs.Count).IsEqualTo(0);
        await Assert.That((await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts"))!.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Upload_RequiresAuthentication()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        factory.Authenticated = false;

        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        var response = await client.PostAsync("/api/receipts", form);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    [Arguments("receipt.gif", "image/gif")]
    [Arguments("receipt.jpg", "image/png")]
    [Arguments("receipt.txt", "text/plain")]
    public async Task Upload_RejectsUnsupportedTypes(string fileName, string contentType)
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;

        using var form = ImageForm(JpegBytes, fileName, contentType);
        var response = await client.PostAsync("/api/receipts", form);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(factory.ImageStore.Blobs.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Upload_RejectsContentThatIsNotAnImage()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;

        using var form = ImageForm([1, 2, 3, 4], "receipt.jpg", "image/jpeg");
        var response = await client.PostAsync("/api/receipts", form);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Upload_RejectsMissingOrEmptyImage()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;

        using var wrongField = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg", field: "file");
        var missing = await client.PostAsync("/api/receipts", wrongField);
        using var empty = ImageForm([], "receipt.jpg", "image/jpeg");
        var emptyResponse = await client.PostAsync("/api/receipts", empty);

        await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(emptyResponse.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Upload_ReturnsServiceUnavailableWhenStorageIsNotConfigured()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        factory.ImageStore.UploadException = new ReceiptIntegrationNotConfiguredException("Receipt storage is not configured.");

        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        var response = await client.PostAsync("/api/receipts", form);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Receipt storage is not configured.");
    }

    [Test]
    public async Task Upload_KeepsReceiptForManualReviewWhenExtractionFails()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        factory.Analyzer.Exception = new RequestFailedException("boom");

        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        form.Add(new StringContent("Remember this purchase"), "description");
        var response = await client.PostAsync("/api/receipts", form);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<ReceiptDto>();
        await Assert.That(created!.ProcessingStatus).IsEqualTo("needs-review");
        await Assert.That(created.ProcessingMessage).Contains("Automatic extraction failed");
        var reloaded = await client.GetFromJsonAsync<ReceiptDto>($"/api/receipts/{created.Id}");
        await Assert.That(reloaded!.Description).IsEqualTo("Remember this purchase");
    }

    [Test]
    public async Task Upload_KeepsReceiptForManualReviewWhenAnalyzerIsNotConfigured()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        factory.Analyzer.Exception = new ReceiptIntegrationNotConfiguredException("Receipt analysis is not configured.");

        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        var response = await client.PostAsync("/api/receipts", form);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<ReceiptDto>();
        await Assert.That(created!.ProcessingMessage).IsEqualTo("Receipt analysis is not configured.");
    }

    [Test]
    [Arguments("request")]
    [Arguments("configuration")]
    [Arguments("authentication")]
    public async Task Delete_RemovesTheImageAndReceiptOnlyAfterStorageSucceeds(string failure)
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        var upload = await client.PostAsync("/api/receipts", form);
        var receipt = (await upload.Content.ReadFromJsonAsync<ReceiptDto>())!;

        factory.ImageStore.DeleteException = failure switch
        {
            "configuration" => new ReceiptIntegrationNotConfiguredException("Receipt storage is not configured."),
            "authentication" => new AuthenticationFailedException("Storage access denied"),
            _ => new RequestFailedException("Storage unavailable"),
        };
        var failed = await client.DeleteAsync($"/api/receipts/{receipt.Id}");
        await Assert.That(failed.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That((await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts"))!.Single().Id).IsEqualTo(receipt.Id);
        await Assert.That(factory.ImageStore.Blobs.Count).IsEqualTo(1);
        await Assert.That(factory.MonthNotifier.Months.Count).IsEqualTo(0);

        factory.ImageStore.DeleteException = null;
        var deleted = await client.DeleteAsync($"/api/receipts/{receipt.Id}");
        await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That((await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts"))!.Length).IsEqualTo(0);
        await Assert.That(factory.ImageStore.Blobs.Count).IsEqualTo(0);
        await Assert.That((await client.GetAsync($"/api/receipts/{receipt.Id}/image")).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(factory.MonthNotifier.Months).IsEquivalentTo([new DateTime(2026, 3, 1)]);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BudgetWebContext>();
        await Assert.That(await db.ReceiptLineItems.CountAsync()).IsEqualTo(0);
        await Assert.That((await client.DeleteAsync($"/api/receipts/{receipt.Id}")).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Delete_RemovesProcessingReceiptAndLateAnalysisDoesNotRecreateIt()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        factory.Analyzer.Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        var uploading = client.PostAsync("/api/receipts", form);
        await factory.Analyzer.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var receipt = (await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts"))!.Single();
        try
        {
            var response = await client.DeleteAsync($"/api/receipts/{receipt.Id}");
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
            await Assert.That(factory.ImageStore.Blobs.Count).IsEqualTo(0);
            await Assert.That((await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts"))!.Length).IsEqualTo(0);
        }
        finally
        {
            factory.Analyzer.Completion.TrySetResult(factory.Analyzer.Result);
        }
        await Assert.That((await uploading).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts"))!.Length).IsEqualTo(0);
        await Assert.That(factory.ImageStore.Blobs.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Delete_FinishesDatabaseCleanupWhenCanceledAfterStorageAndIncludesNewLinks()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        var upload = await client.PostAsync("/api/receipts", form);
        var receipt = (await upload.Content.ReadFromJsonAsync<ReceiptDto>())!;
        using var cancellation = new CancellationTokenSource();
        int expenseId = 0;
        factory.ImageStore.AfterDelete = async () =>
        {
            using var linkScope = factory.Services.CreateScope();
            var db = linkScope.ServiceProvider.GetRequiredService<BudgetWebContext>();
            var expense = new ExpenseCategoryItem { Date = new DateTime(2026, 4, 6), Description = "Concurrent expense" };
            db.ExpenseCategoryItems.Add(expense);
            await db.SaveChangesAsync();
            expenseId = expense.ID;
            db.ReceiptExpenseLinks.Add(new ReceiptExpenseLink { ReceiptId = receipt.Id, ExpenseCategoryItemId = expense.ID });
            await db.SaveChangesAsync();
            cancellation.Cancel();
        };

        using var scope = factory.Services.CreateScope();
        var controller = ActivatorUtilities.CreateInstance<ReceiptsController>(scope.ServiceProvider);
        var deleted = await controller.Delete(receipt.Id, cancellation.Token);
        await Assert.That(deleted).IsTypeOf<Microsoft.AspNetCore.Mvc.NoContentResult>();
        var verificationDb = scope.ServiceProvider.GetRequiredService<BudgetWebContext>();
        await Assert.That(await verificationDb.Receipts.CountAsync()).IsEqualTo(0);
        await Assert.That(await verificationDb.ReceiptExpenseLinks.CountAsync()).IsEqualTo(0);
        await Assert.That(await verificationDb.ReceiptLineItems.CountAsync()).IsEqualTo(0);
        await Assert.That((await verificationDb.ExpenseCategoryItems.SingleAsync()).ID).IsEqualTo(expenseId);
        await Assert.That(factory.MonthNotifier.Months).IsEquivalentTo([new DateTime(2026, 3, 1), new DateTime(2026, 4, 1)]);
    }

    [Test]
    public async Task Upload_LateAnalysisDoesNotRecreateAReviewedThenDeletedReceipt()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        factory.Analyzer.Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        var uploading = client.PostAsync("/api/receipts", form);
        await factory.Analyzer.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var receipt = (await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts"))!.Single();
        try
        {
            await client.PutAsJsonAsync($"/api/receipts/{receipt.Id}", new ReceiptUpdateRequest(
                "Reviewed", new DateTime(2026, 3, 8), 999, null, []));
            await Assert.That((await client.DeleteAsync($"/api/receipts/{receipt.Id}")).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        }
        finally
        {
            factory.Analyzer.Completion.TrySetResult(factory.Analyzer.Result);
        }
        await Assert.That((await uploading).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BudgetWebContext>();
        await Assert.That(await db.Receipts.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.ReceiptLineItems.CountAsync()).IsEqualTo(0);
        await Assert.That(factory.ImageStore.Blobs.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Upload_LateAnalysisDoesNotOverwriteSavedManualCorrections(bool failAnalysis)
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        factory.Analyzer.Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        var uploading = client.PostAsync("/api/receipts", form);
        await factory.Analyzer.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var receipt = (await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts"))!.Single();
        await Assert.That(receipt.ProcessingStatus).IsEqualTo("processing");
        var correction = await client.PutAsJsonAsync($"/api/receipts/{receipt.Id}", new ReceiptUpdateRequest(
            "Manual merchant", new DateTime(2026, 3, 8), 999, "Manual note", [new("Manual item", 999)]));
        await Assert.That(correction.StatusCode).IsEqualTo(HttpStatusCode.OK);
        if (failAnalysis)
            factory.Analyzer.Completion.SetException(new RequestFailedException("Analysis failed"));
        else
            factory.Analyzer.Completion.SetResult(factory.Analyzer.Result);
        var completed = await uploading;
        var returned = (await completed.Content.ReadFromJsonAsync<ReceiptDto>())!;
        await Assert.That(returned.MerchantName).IsEqualTo("Manual merchant");
        await Assert.That(returned.TotalAmountCents).IsEqualTo(999);
        await Assert.That(returned.TransactionDate).IsEqualTo(new DateTime(2026, 3, 8));
        await Assert.That(returned.ProcessingStatus).IsEqualTo("reviewed");
        await Assert.That(returned.LineItems.Single().Description).IsEqualTo("Manual item");
        var persisted = (await client.GetFromJsonAsync<ReceiptDto>($"/api/receipts/{receipt.Id}"))!;
        await Assert.That(persisted.MerchantName).IsEqualTo("Manual merchant");
        await Assert.That(persisted.TotalAmountCents).IsEqualTo(999);
    }

    [Test]
    [Arguments("wrong-total")]
    [Arguments("missing-date")]
    [Arguments("far-away-date")]
    public async Task Convert_ExplicitReceiptOutsideSuggestions_LinksHistoryAndPreservesRequest(string receiptData)
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        factory.Analyzer.Result = factory.Analyzer.Result with
        {
            TotalAmountCents = receiptData == "wrong-total" ? 9900 : 1250,
            TransactionDate = receiptData switch
            {
                "missing-date" => null,
                "far-away-date" => new DateTime(2025, 6, 1),
                _ => new DateTime(2026, 3, 4),
            },
        };
        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        var upload = await client.PostAsync("/api/receipts", form);
        await Assert.That(upload.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var receipt = (await upload.Content.ReadFromJsonAsync<ReceiptDto>())!;

        int pendingId;
        int categoryId;
        string version;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BudgetWebContext>();
            var category = new ExpenseCategory { Name = "Food", CurrentBalance = 10000 };
            var pending = new PendingExpense { Date = new DateTime(2026, 3, 4), Description = "Bank merchant", Amount = 1250, IsDebit = true };
            db.ExpenseCategories.Add(category);
            db.PendingExpenses.Add(pending);
            await db.SaveChangesAsync();
            pendingId = pending.ID;
            categoryId = category.ID;
            version = Convert.ToBase64String(pending.Version);
        }

        var matches = await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts/matches?amount=1250&date=2026-03-04");
        await Assert.That(matches!.Length).IsEqualTo(0);
        var available = (await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts"))!.Single();
        await Assert.That(available.Id).IsEqualTo(receipt.Id);
        await Assert.That(available.IsLinked).IsFalse();

        var conversion = await client.PostAsJsonAsync($"/api/pending-expenses/{pendingId}/convert", new ConvertPendingExpenseRequest(
            "My edited expense", new DateTime(2026, 4, 6), [new ConvertPendingExpenseItemRequest(categoryId, 1400)], version,
            Notes: "My expense note", ReceiptId: receipt.Id));
        await Assert.That(conversion.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var expense = (await client.GetFromJsonAsync<HistoryItemDto[]>("/api/history?month=2026-04-01"))!.Single();
        await Assert.That(expense.Description).IsEqualTo("My edited expense");
        await Assert.That(expense.Date).IsEqualTo(new DateTime(2026, 4, 6));
        await Assert.That(expense.Notes).IsEqualTo("My expense note");
        await Assert.That(expense.Details.Single().Amount).IsEqualTo(-1400);
        await Assert.That(expense.Details.Single().ExpenseCategoryId).IsEqualTo(categoryId);
        await Assert.That(expense.Receipt!.Id).IsEqualTo(receipt.Id);
        await Assert.That(expense.Receipt.IsLinked).IsTrue();
        await Assert.That(expense.Receipt.TotalAmountCents).IsEqualTo(receipt.TotalAmountCents);
        await Assert.That(expense.Receipt.TransactionDate).IsEqualTo(receipt.TransactionDate);
        await Assert.That((await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts"))!.Single().IsLinked).IsTrue();

        using var verificationScope = factory.Services.CreateScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<BudgetWebContext>();
        await Assert.That(await verificationDb.PendingExpenses.CountAsync()).IsEqualTo(0);
        var link = await verificationDb.ReceiptExpenseLinks.SingleAsync();
        await Assert.That(link.ReceiptId).IsEqualTo(receipt.Id);
        await Assert.That(link.ExpenseCategoryItemId).IsEqualTo(expense.Id);
        await Assert.That((await verificationDb.ExpenseCategories.SingleAsync()).CurrentBalance).IsEqualTo(8600);
    }

    [Test]
    [Arguments("nonexistent")]
    [Arguments("already-used")]
    [Arguments("credit")]
    public async Task Convert_ExplicitReceipt_RejectsInvalidLinksWithoutChangingExpenses(string invalidLink)
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        int pendingId;
        int categoryId;
        int receiptId;
        int? existingExpenseId = null;
        string version;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BudgetWebContext>();
            var category = new ExpenseCategory { Name = "Food", CurrentBalance = 10000 };
            var pending = new PendingExpense
            {
                Date = new DateTime(2026, 3, 4),
                Description = "Bank merchant",
                Amount = 1250,
                IsDebit = invalidLink != "credit",
            };
            var receipt = new Receipt
            {
                FileName = "receipt.jpg",
                BlobName = "receipt.jpg",
                TotalAmountCents = 1250,
                TransactionDate = pending.Date,
            };
            db.ExpenseCategories.Add(category);
            db.PendingExpenses.Add(pending);
            if (invalidLink != "nonexistent")
                db.Receipts.Add(receipt);
            await db.SaveChangesAsync();
            if (invalidLink == "already-used")
            {
                var existing = new ExpenseCategoryItem { Date = pending.Date, Description = "Existing expense" };
                db.ExpenseCategoryItems.Add(existing);
                await db.SaveChangesAsync();
                existingExpenseId = existing.ID;
                db.ReceiptExpenseLinks.Add(new ReceiptExpenseLink { ReceiptId = receipt.Id, ExpenseCategoryItemId = existing.ID });
                await db.SaveChangesAsync();
            }
            pendingId = pending.ID;
            categoryId = category.ID;
            receiptId = invalidLink == "nonexistent" ? 999 : receipt.Id;
            version = Convert.ToBase64String(pending.Version);
        }

        var response = await client.PostAsJsonAsync($"/api/pending-expenses/{pendingId}/convert", new ConvertPendingExpenseRequest(
            "My expense", new DateTime(2026, 3, 4), [new ConvertPendingExpenseItemRequest(categoryId, 1250)], version,
            ReceiptId: receiptId));
        await Assert.That(response.StatusCode).IsEqualTo(invalidLink == "already-used" ? HttpStatusCode.Conflict : HttpStatusCode.BadRequest);
        var expectedError = invalidLink switch
        {
            "nonexistent" => "The selected receipt was not found.",
            "already-used" => "The selected receipt is already linked to an expense.",
            _ => "Receipts can only be linked to pending expenses.",
        };
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains(expectedError);

        using var verificationScope = factory.Services.CreateScope();
        var dbAfter = verificationScope.ServiceProvider.GetRequiredService<BudgetWebContext>();
        await Assert.That((await dbAfter.PendingExpenses.SingleAsync()).ID).IsEqualTo(pendingId);
        await Assert.That(await dbAfter.ExpenseCategoryItems.CountAsync()).IsEqualTo(existingExpenseId.HasValue ? 1 : 0);
        await Assert.That(await dbAfter.ExpenseCategoryItemDetails.CountAsync()).IsEqualTo(0);
        await Assert.That((await dbAfter.ExpenseCategories.SingleAsync()).CurrentBalance).IsEqualTo(10000);
        var links = await dbAfter.ReceiptExpenseLinks.ToArrayAsync();
        await Assert.That(links.Length).IsEqualTo(existingExpenseId.HasValue ? 1 : 0);
        if (existingExpenseId.HasValue)
        {
            await Assert.That(links.Single().ReceiptId).IsEqualTo(receiptId);
            await Assert.That(links.Single().ExpenseCategoryItemId).IsEqualTo(existingExpenseId.Value);
        }
        await Assert.That(factory.MonthNotifier.Months.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ReceiptLifecycle_CategorizedDeletionPreservesExpenseAndRefreshesHistory()
    {
        var (factory, client) = await CreateAsync();
        using var _ = factory;
        using var form = ImageForm(JpegBytes, "receipt.jpg", "image/jpeg");
        form.Add(new StringContent(GeometryJson), "imageGeometry");
        var upload = await client.PostAsync("/api/receipts", form);
        var receipt = (await upload.Content.ReadFromJsonAsync<ReceiptDto>())!;
        var corrected = await client.PutAsJsonAsync($"/api/receipts/{receipt.Id}", new ReceiptUpdateRequest(
            "Corrected merchant", new DateTime(2026, 3, 5), 1300, "Original receipt note", []));
        await Assert.That(corrected.StatusCode).IsEqualTo(HttpStatusCode.OK);

        int pendingId;
        int categoryId;
        string version;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BudgetWebContext>();
            var category = new ExpenseCategory { Name = "Food" };
            var pending = new PendingExpense { Date = new DateTime(2026, 3, 4), Description = "Bank merchant", Amount = 1300, IsDebit = true };
            db.ExpenseCategories.Add(category);
            db.PendingExpenses.Add(pending);
            await db.SaveChangesAsync();
            pendingId = pending.ID;
            categoryId = category.ID;
            version = Convert.ToBase64String(pending.Version);
        }

        var matches = await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts/matches?amount=1300&date=2026-03-04");
        await Assert.That(matches!.Single().Id).IsEqualTo(receipt.Id);
        await Assert.That(matches!.Single().IsLinked).IsFalse();
        await Assert.That(matches!.Single().ImageGeometry!.ToJson()).IsEqualTo(GeometryJson);
        var conversion = await client.PostAsJsonAsync($"/api/pending-expenses/{pendingId}/convert", new ConvertPendingExpenseRequest(
            "My expense description", new DateTime(2026, 4, 6), [new ConvertPendingExpenseItemRequest(categoryId, 1300)], version,
            Notes: "My expense note", ReceiptId: receipt.Id));
        await Assert.That(conversion.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var history = await client.GetFromJsonAsync<HistoryItemDto[]>("/api/history?month=2026-04-01");
        var expense = history!.Single();
        await Assert.That(expense.Description).IsEqualTo("My expense description");
        await Assert.That(expense.Date).IsEqualTo(new DateTime(2026, 4, 6));
        await Assert.That(expense.Notes).IsEqualTo("My expense note");
        await Assert.That(expense.Receipt!.Id).IsEqualTo(receipt.Id);
        await Assert.That(expense.Receipt.MerchantName).IsEqualTo("Corrected merchant");
        await Assert.That(expense.Receipt.IsLinked).IsTrue();
        await Assert.That(expense.Receipt.ImageGeometry!.ToJson()).IsEqualTo(GeometryJson);
        await Assert.That((await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts"))!.Single().IsLinked).IsTrue();
        await Assert.That((await client.GetFromJsonAsync<ReceiptDto[]>("/api/receipts/matches?amount=1300&date=2026-03-04"))!.Length).IsEqualTo(0);
        factory.MonthNotifier.Months.Clear();
        factory.ImageStore.DeleteException = new RequestFailedException("Storage unavailable");
        var failed = await client.DeleteAsync($"/api/receipts/{receipt.Id}");
        await Assert.That(failed.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That(await client.GetByteArrayAsync($"/api/receipts/{receipt.Id}/image")).IsEquivalentTo(JpegBytes);
        using (var failedScope = factory.Services.CreateScope())
        {
            var db = failedScope.ServiceProvider.GetRequiredService<BudgetWebContext>();
            await Assert.That(await db.Receipts.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.ReceiptExpenseLinks.CountAsync()).IsEqualTo(1);
        }
        await Assert.That(factory.MonthNotifier.Months.Count).IsEqualTo(0);

        factory.ImageStore.DeleteException = null;
        await Assert.That((await client.DeleteAsync($"/api/receipts/{receipt.Id}")).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        var remaining = (await client.GetFromJsonAsync<HistoryItemDto[]>("/api/history?month=2026-04-01"))!.Single();
        await Assert.That(remaining.Receipt).IsNull();
        await Assert.That(remaining.Id).IsEqualTo(expense.Id);
        await Assert.That(remaining.Description).IsEqualTo(expense.Description);
        await Assert.That(remaining.Date).IsEqualTo(expense.Date);
        await Assert.That(remaining.Notes).IsEqualTo(expense.Notes);
        await Assert.That(remaining.Details.Single().Amount).IsEqualTo(-1300);
        await Assert.That(remaining.Details.Single().ExpenseCategoryId).IsEqualTo(categoryId);
        await Assert.That(remaining.Details.Single().Id).IsEqualTo(expense.Details.Single().Id);
        await Assert.That(factory.MonthNotifier.Months).IsEquivalentTo([new DateTime(2026, 3, 1), new DateTime(2026, 4, 1)]);
        await Assert.That(factory.ImageStore.Blobs.Count).IsEqualTo(0);
        using var verificationScope = factory.Services.CreateScope();
        var verificationDb = verificationScope.ServiceProvider.GetRequiredService<BudgetWebContext>();
        await Assert.That(await verificationDb.ExpenseCategoryItems.CountAsync()).IsEqualTo(1);
        await Assert.That(await verificationDb.ExpenseCategoryItemDetails.CountAsync()).IsEqualTo(1);
        await Assert.That(await verificationDb.ExpenseCategories.CountAsync()).IsEqualTo(1);
        await Assert.That(await verificationDb.ReceiptExpenseLinks.CountAsync()).IsEqualTo(0);
        await Assert.That(await verificationDb.Receipts.CountAsync()).IsEqualTo(0);
    }
}