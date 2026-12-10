using Microsoft.Extensions.Options;
using WebhookInbox.Api;
using WebhookInbox.Assinatura;
using WebhookInbox.Inbox;
using WebhookInbox.Processamento;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(TimeProvider.System);

builder.Services.AddOptions<OpcoesDeWebhook>()
    .Bind(builder.Configuration.GetSection(OpcoesDeWebhook.Secao))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<OpcoesDeWebhook>, ValidadorDeOpcoesDeWebhook>();

builder.Services.AddSingleton(sp => new ArmazemDaInbox(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("Inbox") ?? "Data Source=webhooks.db",
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<VerificadorDeAssinatura>();
builder.Services.AddSingleton<IManipuladorDeEvento, ManipuladorDeCobranca>();
builder.Services.AddSingleton<ProcessadorDaInbox>();
builder.Services.AddHostedService<TrabalhadorDaInbox>();

builder.Services.AddHealthChecks();

var app = builder.Build();

await app.Services.GetRequiredService<ArmazemDaInbox>().CriarEsquemaAsync();

app.MapOpenApi();
app.MapHealthChecks("/health");
app.MapearWebhooks();

app.MapGet("/cobrancas/{id}", async (string id, ArmazemDaInbox armazem, CancellationToken ct) =>
{
    await using var c = await armazem.AbrirAsync(ct);
    await using var cmd = c.CreateCommand();
    cmd.CommandText = "select status, valor_centavos, ocorrido_em, evento_id from cobrancas where id = $id";
    cmd.Parameters.AddWithValue("$id", id);
    await using var l = await cmd.ExecuteReaderAsync(ct);
    return await l.ReadAsync(ct)
        ? Results.Ok(new { id, status = l.GetString(0), valorCentavos = l.GetInt64(1), ocorridoEm = l.GetString(2), eventoId = l.GetString(3) })
        : Results.NotFound();
});

app.Run();

public partial class Program;
