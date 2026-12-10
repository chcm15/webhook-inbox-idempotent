using System.Text.Json;
using WebhookInbox.Inbox;

namespace WebhookInbox.Processamento;

/// <summary>Trata um tipo de evento. Pode rodar mais de uma vez para o mesmo evento (prazo vencido), então precisa ser idempotente.</summary>
public interface IManipuladorDeEvento
{
    bool Atende(string tipo);

    Task ProcessarAsync(ItemDaInbox evento, CancellationToken ct);
}

/// <summary>
/// Atualiza o status de uma cobrança fictícia. Eventos podem chegar fora de ordem: só aplica se o
/// "ocorridoEm" do evento for mais novo que o último aplicado. Isso também torna o efeito idempotente.
/// </summary>
public sealed class ManipuladorDeCobranca(ArmazemDaInbox armazem) : IManipuladorDeEvento
{
    private static readonly Dictionary<string, string> StatusPorTipo = new(StringComparer.Ordinal)
    {
        ["cobranca.paga"] = "Paga",
        ["cobranca.estornada"] = "Estornada",
        ["cobranca.vencida"] = "Vencida",
    };

    public bool Atende(string tipo) => StatusPorTipo.ContainsKey(tipo);

    public async Task ProcessarAsync(ItemDaInbox evento, CancellationToken ct)
    {
        using var json = JsonDocument.Parse(evento.Corpo);
        var raiz = json.RootElement;
        var ocorridoEm = raiz.GetProperty("ocorridoEm").GetDateTimeOffset();
        var dados = raiz.GetProperty("dados");
        var cobranca = dados.GetProperty("cobrancaId").GetString() ?? throw new FormatException("cobrancaId vazio.");
        var valor = dados.GetProperty("valorCentavos").GetInt64();

        await using var c = await armazem.AbrirAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText =
            """
            insert into cobrancas (id, status, valor_centavos, ocorrido_em, evento_id)
            values ($id, $status, $valor, $ocorrido, $evento)
            on conflict (id) do update set
                status = excluded.status, valor_centavos = excluded.valor_centavos,
                ocorrido_em = excluded.ocorrido_em, evento_id = excluded.evento_id
            where excluded.ocorrido_em > cobrancas.ocorrido_em
            """;
        cmd.Parameters.AddWithValue("$id", cobranca);
        cmd.Parameters.AddWithValue("$status", StatusPorTipo[evento.Tipo]);
        cmd.Parameters.AddWithValue("$valor", valor);
        cmd.Parameters.AddWithValue("$ocorrido", ArmazemDaInbox.Texto(ocorridoEm));
        cmd.Parameters.AddWithValue("$evento", evento.EventoId);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
