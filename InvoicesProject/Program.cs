
using Azure;
using Azure.AI.DocumentIntelligence;
using Azure.Storage.Blobs;

namespace InvoicesProject
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // Add services to the container.

            builder.Services.AddControllers();
            // Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddSwaggerGen();

            builder.Services.AddSingleton(new BlobServiceClient(builder.Configuration["Storage:ConnectionString"] 
                ?? throw new InvalidOperationException("Storage:ConnectionString is missing")));

            builder.Services.AddSingleton(new DocumentIntelligenceClient(new Uri(builder.Configuration["DocumentIntelligence:Endpoint"] 
                ?? throw new InvalidOperationException("DocumentIntelligence: Endpoint is missing")), 
                new AzureKeyCredential(builder.Configuration["DocumentIntelligence:Key"] 
                ?? throw new InvalidOperationException("DocumentIntelligence: Key is missing"))
                ));

            builder.Services.AddSingleton(new SqlSettings(builder.Configuration.GetConnectionString("Sql") 
                ?? throw new InvalidOperationException("Connection String: SQL is missing")));

            var app = builder.Build();

            // Configure the HTTP request pipeline.
            if (app.Environment.IsDevelopment())
            {
                app.UseSwagger();
                app.UseSwaggerUI();
            }

            app.UseHttpsRedirection();

            app.UseAuthorization();


            app.MapControllers();

            app.Run();
        }
    }
}
