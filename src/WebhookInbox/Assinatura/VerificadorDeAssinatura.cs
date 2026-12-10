using System.Security.Cryptography;
using System.Text;

namespace WebhookInbox.Assinatura;

public enum FalhaDeVerificacao
{
    Nenhuma,
    TimestampInvalido,
    ForaDaJanela,
    AssinaturaInvalida,
}

/// <summary>
/// Verifica webhooks no formato do Standard Webhooks: o remetente assina "{id}.{timestamp}.{corpo}" com HMAC-SHA256
/// e envia "v1,{base64}" no cabeçalho, podendo mandar várias assinaturas separadas por espaço.
/// Incluir o id e o timestamp no conteúdo assinado impede trocar qualquer um deles sem invalidar a assinatura.
/// </summary>
public sealed class VerificadorDeAssinatura(TimeProvider relogio)
{
    public const string Versao = "v1";

    /// <summary>Assina como o remetente faria. Usado nos testes e no exemplo do README.</summary>
    public static string Assinar(byte[] segredo, string id, long timestamp, ReadOnlySpan<byte> corpo) =>
        $"{Versao},{Convert.ToBase64String(Calcular(segredo, id, timestamp, corpo))}";

    public FalhaDeVerificacao Verificar(
        IReadOnlyList<byte[]> segredos, string id, string timestamp, string cabecalhoAssinatura, ReadOnlySpan<byte> corpo, TimeSpan tolerancia)
    {
        if (!long.TryParse(timestamp, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var segundos))
        {
            return FalhaDeVerificacao.TimestampInvalido;
        }

        // Janela nos dois sentidos: barra replay de mensagem antiga e relógio do remetente adiantado demais.
        var enviadoEm = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(segundos, 0, 253402300799));
        if ((relogio.GetUtcNow() - enviadoEm).Duration() > tolerancia)
        {
            return FalhaDeVerificacao.ForaDaJanela;
        }

        var recebidas = ExtrairAssinaturas(cabecalhoAssinatura);
        if (recebidas.Count == 0)
        {
            return FalhaDeVerificacao.AssinaturaInvalida;
        }

        // Vários segredos aceitos ao mesmo tempo permitem rotação sem perder entregas.
        foreach (var segredo in segredos)
        {
            var esperada = Calcular(segredo, id, segundos, corpo);
            foreach (var recebida in recebidas)
            {
                // Comparação em tempo constante: o tempo de resposta não revela quantos bytes acertaram.
                if (CryptographicOperations.FixedTimeEquals(esperada, recebida))
                {
                    return FalhaDeVerificacao.Nenhuma;
                }
            }
        }

        return FalhaDeVerificacao.AssinaturaInvalida;
    }

    private static List<byte[]> ExtrairAssinaturas(string cabecalho)
    {
        var assinaturas = new List<byte[]>();
        foreach (var parte in cabecalho.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(10))
        {
            var virgula = parte.IndexOf(',');
            if (virgula <= 0 || parte[..virgula] != Versao)
            {
                continue;
            }

            var bytes = new byte[32];
            if (Convert.TryFromBase64String(parte[(virgula + 1)..], bytes, out var escritos) && escritos == 32)
            {
                assinaturas.Add(bytes);
            }
        }

        return assinaturas;
    }

    private static byte[] Calcular(byte[] segredo, string id, long timestamp, ReadOnlySpan<byte> corpo)
    {
        var prefixo = Encoding.UTF8.GetBytes($"{id}.{timestamp}.");
        var conteudo = new byte[prefixo.Length + corpo.Length];
        prefixo.CopyTo(conteudo, 0);
        corpo.CopyTo(conteudo.AsSpan(prefixo.Length));
        return HMACSHA256.HashData(segredo, conteudo);
    }
}
