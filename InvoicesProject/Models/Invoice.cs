namespace InvoicesProject.Models
{
    public record Invoice(
        Guid id,
        string FileName,
        string BlobName,
        string Status,
        DateTime UploadedAt,
        string? InvoiceNumber,
        decimal? Amount,
        string? CurrencyCode
       );
}
