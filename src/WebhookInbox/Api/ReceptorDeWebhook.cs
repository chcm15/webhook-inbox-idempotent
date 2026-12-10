using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using WebhookInbox.Assinatura;
using WebhookInbox.Inbox;

namespace WebhookInbox.Api;

/// <summary>
/// Recebe o webhook e responde rápido: valida tamanho, cabeçalhos, janela de tempo e assinatura,
/// grava na inbox e devolve 202. O processamento acontece depois, fora da requisição.
/// </summary>
public static class ReceptorDeWebhook
{
    public const string CabecalhoId = "webhook-id";
    public const string CabecalhoTimestamp = "webhook-timestamp";
    public const string CabecalhoAssinatura = "webhook-signature";
    public const int TamanhoMaximoDoId = 128;

    public static void MapearWebhooks(this IEndpointRouteBuilder app)
    {
        app.MapPost("/webhooks/{fornecedor}", ReceberAsync);

        app.MapGet("/inbox/{fornecedor}/{eventoId}", async (string fornecedor, string eventoId, ArmazemDaInbox armazem, CancellationToken ct) =>
            await armazem.ObterAsync(fornecedor, eventoId, ct) is { } situacao ? Results.Ok(situacao) : Results.NotFound());

        app.MapGet("/inbox", async (ArmazemDaInbox armazem, CancellationToken ct) => Results.Ok(await armazem.ContarPorStatusAsync(ct)));
    }

    internal static async Task<IResult> ReceberAsync(
        string fornecedor,
        HttpRequest requisicao,
        IOptions<OpcoesDeWebhook> opcoes,
        VerificadorDeAssinatura verificador,
        ArmazemDaInbox armazem,
        ILoggerFactory logs,
        CancellationToken ct)
    {
        var config = opcoes.Value;
        var log = logs.CreateLogger("Webhooks");

        if (!config.Fornecedores.TryGetValue(fornecedor, out var dadosDoFornecedor))
        {
            return Erro(StatusCodes.Status404NotFound, "fornecedor_desconhecido", "Fornecedor não configurado.");
        }

        if (requisicao.ContentLength > config.TamanhoMaximoBytes)
        {
            return Erro(StatusCodes.Status413PayloadTooLarge, "corpo_grande_demais", $"Limite de {config.TamanhoMaximoBytes} bytes.");
        }

        // O corpo é lido como bytes crus: a assinatura vale para os bytes exatos, não para um JSON reformatado.
        var corpo = await LerComLimiteAsync(requisicao.Body, config.TamanhoMaximoBytes, ct);
        if (corpo is null)
        {
            return Erro(StatusCodes.Status413PayloadTooLarge, "corpo_grande_demais", $"Limite de {config.TamanhoMaximoBytes} bytes.");
        }

        var id = requisicao.Headers[CabecalhoId].ToString();
        var timestamp = requisicao.Headers[CabecalhoTimestamp].ToString();
        var assinatura = requisicao.Headers[CabecalhoAssinatura].ToString();
        if (id.Length is 0 or > TamanhoMaximoDoId || timestamp.Length == 0 || assinatura.Length == 0)
        {
            return Erro(StatusCodes.Status400BadRequest, "cabecalhos_invalidos",
                $"Envie {CabecalhoId} (até {TamanhoMaximoDoId} caracteres), {CabecalhoTimestamp} e {CabecalhoAssinatura}.");
        }

        var falha = verificador.Verificar(dadosDoFornecedor.SegredosEmBytes(), id, timestamp, assinatura, corpo, config.Tolerancia);
        if (falha != FalhaDeVerificacao.Nenhuma)
        {
            // Não registra o corpo: ele não é confiável e pode conter dados pessoais.
            log.LogWarning("Webhook recusado de {Fornecedor}: {Falha}.", fornecedor, falha);
            return falha == FalhaDeVerificacao.AssinaturaInvalida
                ? Erro(StatusCodes.Status401Unauthorized, "assinatura_invalida", "Assinatura não confere.")
                : Erro(StatusCodes.Status401Unauthorized, "fora_da_janela", "Timestamp inválido ou fora da janela de tolerância.");
        }

        var tipo = LerTipo(corpo);
        if (tipo is null)
        {
            return Erro(StatusCodes.Status400BadRequest, "corpo_invalido", "O corpo precisa ser JSON com o campo \"tipo\".");
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(corpo));
        var resultado = await armazem.RegistrarAsync(fornecedor, id, tipo, Encoding.UTF8.GetString(corpo), hash, ct);

        return resultado switch
        {
            ResultadoDoRegistro.Novo => Results.Accepted($"/inbox/{fornecedor}/{Uri.EscapeDataString(id)}", new { id, situacao = "recebido" }),
            ResultadoDoRegistro.Duplicado => Results.Ok(new { id, situacao = "duplicado" }),
            _ => Erro(StatusCodes.Status409Conflict, "id_reutilizado", "Este id já foi recebido com outro conteúdo."),
        };
    }

    private static async Task<byte[]?> LerComLimiteAsync(Stream origem, int limite, CancellationToken ct)
    {
        using var destino = new MemoryStream();
        var buffer = new byte[8192];
        int lidos;
        while ((lidos = await origem.ReadAsync(buffer, ct)) > 0)
        {
            if (destino.Length + lidos > limite)
            {
                return null;
            }

            destino.Write(buffer, 0, lidos);
        }

        return destino.ToArray();
    }

    private static string? LerTipo(byte[] corpo)
    {
        try
        {
            using var json = JsonDocument.Parse(corpo);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("tipo", out var tipo)
                && tipo.ValueKind == JsonValueKind.String
                && tipo.GetString() is { Length: > 0 and <= 100 } valor
                ? valor
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IResult Erro(int status, string codigo, string detalhe) =>
        Results.Problem(detalhe, statusCode: status, extensions: new Dictionary<string, object?> { ["code"] = codigo });
}
