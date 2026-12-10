using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using WebhookInbox.Assinatura;
using WebhookInbox.Inbox;
using WebhookInbox.Processamento;

namespace WebhookInbox.Tests;

/// <summary>App real em memória, com SQLite num arquivo temporário, relógio controlado e o laço de fundo desligado.</summary>
public sealed class WebhookFactory : WebApplicationFactory<Program>
{
    public const string Fornecedor = "cobrancas";

    private readonly string _pasta = Directory.CreateTempSubdirectory("webhook-inbox-tests-").FullName;

    // Segredos gerados na hora: nada sensível fica no repositório.
    public byte[] Segredo { get; } = RandomNumberGenerator.GetBytes(32);

    public byte[] SegredoAntigo { get; } = RandomNumberGenerator.GetBytes(32);

    public FakeTimeProvider Relogio { get; } = new(new DateTimeOffset(2026, 3, 2, 12, 0, 0, TimeSpan.Zero));

    public List<IManipuladorDeEvento> ManipuladoresExtras { get; } = [];

    public ArmazemDaInbox Armazem => Services.GetRequiredService<ArmazemDaInbox>();

    public ProcessadorDaInbox Processador => Services.GetRequiredService<ProcessadorDaInbox>();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Inbox"] = $"Data Source={Path.Combine(_pasta, "inbox.db")}",
            ["Inbox:TrabalhadorAtivo"] = "false",
            [$"Webhooks:Fornecedores:{Fornecedor}:Segredos:0"] = Convert.ToBase64String(Segredo),
            [$"Webhooks:Fornecedores:{Fornecedor}:Segredos:1"] = Convert.ToBase64String(SegredoAntigo),
        }));
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(Relogio);
            foreach (var extra in ManipuladoresExtras)
            {
                services.AddSingleton(extra);
            }
        });
    }

    public HttpRequestMessage Requisicao(string corpo, string? id = null, DateTimeOffset? enviadoEm = null, byte[]? segredo = null, string? assinatura = null)
    {
        id ??= "msg_" + Guid.NewGuid().ToString("N");
        var ts = (enviadoEm ?? Relogio.GetUtcNow()).ToUnixTimeSeconds();
        var req = new HttpRequestMessage(HttpMethod.Post, $"/webhooks/{Fornecedor}")
        {
            Content = new StringContent(corpo, Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("webhook-id", id);
        req.Headers.Add("webhook-timestamp", ts.ToString(System.Globalization.CultureInfo.InvariantCulture));
        req.Headers.Add("webhook-signature", assinatura ?? VerificadorDeAssinatura.Assinar(segredo ?? Segredo, id, ts, Encoding.UTF8.GetBytes(corpo)));
        return req;
    }

    public static string Cobranca(string tipo, string cobrancaId, DateTimeOffset ocorridoEm, long valor = 12990) =>
        $$$"""{"tipo":"{{{tipo}}}","ocorridoEm":"{{{ocorridoEm:O}}}","dados":{"cobrancaId":"{{{cobrancaId}}}","valorCentavos":{{{valor}}}}}""";

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_pasta, recursive: true);
        }
        catch (IOException)
        {
            // Arquivo ainda preso no Windows: a pasta temporária fica para o sistema limpar.
        }
    }
}
