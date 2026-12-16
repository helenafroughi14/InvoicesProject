using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Azure.AI.DocumentIntelligence;

namespace InvoicesProject.Controllers
{
    [ApiController]
    [Route("invoices")]
    public class InvoicesController : ControllerBase
    {

        private readonly IConfiguration _config;
        private readonly ILogger<InvoicesController> _logger;

        private const string StatusUploaded = "Uploaded";
        private const string StatusProcessed = "Processed";
        private const string StatusNeedsReview = "NeedsReview";
        private const string StatusFailed = "Failed";

        public InvoicesController(IConfiguration config, ILogger<InvoicesController> logger)
        {
            _config = config;
            _logger = logger;
        }

        [HttpPost]
        public async Task<IActionResult> Upload(IFormFile? file, CancellationToken ct)
        {
            //validate the file

            if (file == null)
            {
                return BadRequest("File is empty.");
            }

            if (file.Length == 0)
            {
                return BadRequest("File content is empty.");
            }

            using var stream = file.OpenReadStream();
            byte[] buffer = new byte[4];


            var read = await stream.ReadAsync(buffer, 0, buffer.Length, ct);
            if (read < 4) return BadRequest("Only PDF are allowed.");

            bool isPdf =
                buffer[0] == 0x25 && // %
                buffer[1] == 0x50 && // P
                buffer[2] == 0x44 && // D
                buffer[3] == 0x46;   // F

            if (!isPdf)
            {
                return BadRequest("Only PDF are allowed.");
            }

            var name = Path.GetFileName(file.FileName);
            if (name.Length > 260) { return BadRequest("File name too long."); }

            //upload to blob storage

            var storageConnString = _config["Storage:ConnectionString"];
            var containerName = _config["Storage:ContainerName"];

            var sqlConnString = _config.GetConnectionString("Sql");


            var container = new BlobContainerClient(storageConnString, containerName);
            var id = Guid.NewGuid();
            var blobName = $"{id}.pdf";

            BlobClient blob = container.GetBlobClient(blobName);
            stream.Position = 0;


            try
            {
                await container.CreateIfNotExistsAsync(cancellationToken: ct);
                await blob.UploadAsync(stream, new BlobUploadOptions
                {
                    HttpHeaders = new BlobHttpHeaders { ContentType = "application/pdf" }
                }, ct);
            }

            catch (RequestFailedException ex)
            {
                _logger.LogError(ex, "Blob storage operation failed for:{blobName}. Status: {Status}, ErrorCode:{ErrorCode}", blobName, ex.Status, ex.ErrorCode);
                return StatusCode(502, "Could not store the file. Please try again.");
            }


            //insert row in sql
            try
            {
                await using var conn = new SqlConnection(sqlConnString);
                await conn.OpenAsync(ct);

                await using var cmd = new SqlCommand(
                    " INSERT INTO Invoices (Id, FileName, BlobName, Status, UploadedAt )" +
                    " VALUES (@id, @fn, @bn, @st, SYSUTCDATETIME()) ", conn);

                cmd.Parameters.AddWithValue("@id", id);
                cmd.Parameters.AddWithValue("@fn", name);
                cmd.Parameters.AddWithValue("@bn", blobName);
                cmd.Parameters.AddWithValue("@st", StatusUploaded);



                await cmd.ExecuteNonQueryAsync(ct);
            }

            catch (Exception ex)
            {
                _logger.LogError(ex, "SQL insert failed for blob {BlobName}", blobName);

                try
                {
                    await blob.DeleteIfExistsAsync(cancellationToken: ct);
                }

                catch (Exception cleanupEx)
                {
                    _logger.LogError(cleanupEx, "Cleanup failed, orphaned blob {blobName}", blobName);


                }

                return StatusCode(500, "Could not save invoice. Please try again.");
            }

            // return a response
            return CreatedAtRoute("GetInvoice", new { id }, new { id, blobName, status = StatusUploaded });
        }

        [HttpGet("{id:guid}", Name ="GetInvoice")]
        public async Task<IActionResult> GetById(Guid id,CancellationToken ct) 
        {
            //open an sql connection
            await using var conn = new SqlConnection(_config.GetConnectionString("Sql"));
            await conn.OpenAsync(cancellationToken:ct);

            //select the row where id is @id
            await using var cmd = new SqlCommand(
                "SELECT Id, FileName, BlobName, Status, UploadedAt  FROM Invoices WHERE Id = @id", conn
                );
            cmd.Parameters.AddWithValue("@id", id);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken: ct);

            //no row found? then return not found.
            if (!await reader.ReadAsync(ct))
            {
                return NotFound();
            }

            //row found? return ok and its fields.

            return Ok(new
            {
                id = reader.GetGuid(0),
                fileName = reader.GetString(1),
                blobName = reader.GetString(2),
                status = reader.GetString(3),
                uploadedAt = reader.GetDateTime(4)
            });
        }

        [HttpPost("{id:guid}/analyze", Name ="Analyze")]
        public async Task<IActionResult> Analyze(Guid id,CancellationToken ct)
        {

             //SQL Connection 
            await using var conn = new SqlConnection(_config.GetConnectionString("Sql"));
            await conn.OpenAsync(ct);

            //Search and get the Blob file from the id
            await using var lookup = new SqlCommand(
                "SELECT BlobName, Status FROM Invoices WHERE Id = @id", conn
                );

            lookup.Parameters.AddWithValue("@id", id);

            string blobName;

            await using (var reader = await lookup.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct))
                {
                    return NotFound();
                }
                blobName = reader.GetString(0);
                var status = reader.GetString(1);

                if (status != StatusUploaded) //Only allowing analyzing a row whose status is Uploaded, so calling endpoint twice doesnt redo the work.
                {
                    return Conflict($"Invoice is already {status}.");
                }
            }

            // Donwload and Analyze: 

            AnalyzeResult? result = null;

            try
            {
                //Download from azure
                var container = new BlobContainerClient(
                    _config["Storage:ConnectionString"],
                    _config["Storage:ContainerName"]
                    );

                var downloaded = await container.GetBlobClient(blobName)
                    .DownloadContentAsync(ct);

                //Document Intelligence client
                var client = new DocumentIntelligenceClient(
                    new Uri(_config["DocumentIntelligence:Endpoint"]),
                    new AzureKeyCredential(_config["DocumentIntelligence:Key"])
                    );

                var operation = await client.AnalyzeDocumentAsync(WaitUntil.Completed, modelId: "prebuilt-invoice", downloaded.Value.Content, ct);
                // .Value gives the actual results of the operation
                result = operation.Value;
            }

            catch (RequestFailedException ex)
            {
                _logger.LogError(ex, "Analyze failed for {BlobName}. Status: {Status}, ErrorCode: {ErrorCode}",blobName, ex.Status, ex.ErrorCode);
            }

            //read fields
            var doc = result?.Documents.FirstOrDefault();

            DocumentField? Field(string name)=> 
                doc is not null && doc.Fields.TryGetValue(name, out var f) ? f : null;

            var invNumber = Field("InvoiceId")?.ValueString;
            var amount = Field("InvoiceTotal")?.ValueCurrency?.Amount;
            var currencyCode = Field("InvoiceTotal")?.ValueCurrency?.CurrencyCode;
            var vendorName = Field("VendorName")?.ValueString;


            //Decide status before updating SQL table

            string currentStatus;
            if (result is null)
                currentStatus = StatusFailed;
            else if (invNumber is null || amount is null || vendorName is null)
                currentStatus = StatusNeedsReview;
            else
                currentStatus = StatusProcessed;

            //SQL Update table with new fields + updated status

            await using var update = new SqlCommand(
                @"Update Invoices SET InvoiceNumber = @inv, Amount = @amount, CurrencyCode =@cn, VendorName = @vn, Status = @st WHERE Id = @id ", conn);

            update.Parameters.AddWithValue("@inv", (object?)invNumber ?? DBNull.Value);
            update.Parameters.AddWithValue("@amount", (object?)(decimal?)amount ?? DBNull.Value);
            update.Parameters.AddWithValue("@cn", (object?)currencyCode ?? DBNull.Value);
            update.Parameters.AddWithValue("@vn", (object?)vendorName ?? DBNull.Value);
            update.Parameters.AddWithValue("@st", currentStatus);
            update.Parameters.AddWithValue("@id", id);

            await update.ExecuteNonQueryAsync(ct);

            if (currentStatus == StatusFailed)
            {
                return StatusCode(502, "Could not analyze document. Please try again.");
            }

            return Ok(new { id, currentStatus, invNumber, amount, currencyCode, vendorName });
        }

    }
}