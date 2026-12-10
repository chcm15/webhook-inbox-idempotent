using System.Globalization;
using Microsoft.Data.Sqlite;

namespace WebhookInbox.Inbox;

public enum ResultadoDoRegistro
{
    Novo,
    Duplicado,
    Conflito,
}

public enum StatusDaInbox
{
    Pendente,
    Processando,
    Processado,
    Morto,
}

public sealed record ItemDaInbox(long Id, string Fornecedor, string EventoId, string Tipo, string Corpo, int Tentativas);

public sealed record SituacaoDoEvento(string Status, int Tentativas, string? UltimoErro, DateTimeOffset RecebidoEm, DateTimeOffset? ProcessadoEm);

/// <summary>
/// Inbox em SQLite. A chave única (fornecedor, evento_id) é a defesa contra entrega repetida:
/// o segundo INSERT do mesmo evento não grava nada, mesmo com requisições simultâneas.
/// </summary>
public sealed class ArmazemDaInbox(string conexao, TimeProvider relogio)
{
    public async Task CriarEsquemaAsync(CancellationToken ct = default)
    {
        await using var c = await AbrirAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText =
            """
            pragma journal_mode = wal;
            create table if not exists inbox (
                id                  integer primary key autoincrement,
                fornecedor          text    not null,
                evento_id           text    not null,
                tipo                text    not null,
                corpo               text    not null,
                hash_corpo          text    not null,
                recebido_em         text    not null,
                status              text    not null,
                tentativas          integer not null default 0,
                proxima_tentativa   text    not null,
                bloqueado_ate       text    null,
                ultimo_erro         text    null,
                processado_em       text    null,
                unique (fornecedor, evento_id)
            );
            create index if not exists ix_inbox_fila on inbox (status, proxima_tentativa);
            create table if not exists cobrancas (
                id              text    primary key,
                status          text    not null,
                valor_centavos  integer not null,
                ocorrido_em     text    not null,
                evento_id       text    not null
            );
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<ResultadoDoRegistro> RegistrarAsync(string fornecedor, string eventoId, string tipo, string corpo, string hashCorpo, CancellationToken ct = default)
    {
        var agora = Texto(relogio.GetUtcNow());
        await using var c = await AbrirAsync(ct);

        await using (var insere = c.CreateCommand())
        {
            insere.CommandText =
                """
                insert into inbox (fornecedor, evento_id, tipo, corpo, hash_corpo, recebido_em, status, proxima_tentativa)
                values ($fornecedor, $evento, $tipo, $corpo, $hash, $agora, 'Pendente', $agora)
                on conflict (fornecedor, evento_id) do nothing
                """;
            insere.Parameters.AddWithValue("$fornecedor", fornecedor);
            insere.Parameters.AddWithValue("$evento", eventoId);
            insere.Parameters.AddWithValue("$tipo", tipo);
            insere.Parameters.AddWithValue("$corpo", corpo);
            insere.Parameters.AddWithValue("$hash", hashCorpo);
            insere.Parameters.AddWithValue("$agora", agora);
            if (await insere.ExecuteNonQueryAsync(ct) == 1)
            {
                return ResultadoDoRegistro.Novo;
            }
        }

        // Mesmo id já registrado: repetição legítima se o corpo é idêntico, conflito se mudou.
        await using var consulta = c.CreateCommand();
        consulta.CommandText = "select hash_corpo from inbox where fornecedor = $fornecedor and evento_id = $evento";
        consulta.Parameters.AddWithValue("$fornecedor", fornecedor);
        consulta.Parameters.AddWithValue("$evento", eventoId);
        var hashGravado = (string)(await consulta.ExecuteScalarAsync(ct))!;
        return hashGravado == hashCorpo ? ResultadoDoRegistro.Duplicado : ResultadoDoRegistro.Conflito;
    }

    /// <summary>
    /// Reserva o próximo item pronto com um prazo (lease). Se o processo cair no meio, o prazo vence
    /// e o item volta a ser elegível, sem intervenção manual.
    /// </summary>
    public async Task<ItemDaInbox?> ReservarProximoAsync(TimeSpan prazo, CancellationToken ct = default)
    {
        var agora = relogio.GetUtcNow();
        await using var c = await AbrirAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText =
            """
            update inbox set status = 'Processando', bloqueado_ate = $ate
            where id = (
                select id from inbox
                where (status = 'Pendente' and proxima_tentativa <= $agora)
                   or (status = 'Processando' and bloqueado_ate <= $agora)
                order by id
                limit 1)
            returning id, fornecedor, evento_id, tipo, corpo, tentativas
            """;
        cmd.Parameters.AddWithValue("$agora", Texto(agora));
        cmd.Parameters.AddWithValue("$ate", Texto(agora + prazo));
        await using var leitor = await cmd.ExecuteReaderAsync(ct);
        if (!await leitor.ReadAsync(ct))
        {
            return null;
        }

        return new ItemDaInbox(leitor.GetInt64(0), leitor.GetString(1), leitor.GetString(2), leitor.GetString(3), leitor.GetString(4), leitor.GetInt32(5));
    }

    public Task ConcluirAsync(long id, CancellationToken ct = default) =>
        ExecutarAsync(
            "update inbox set status = 'Processado', processado_em = $agora, bloqueado_ate = null where id = $id",
            ct, ("$id", id), ("$agora", Texto(relogio.GetUtcNow())));

    public Task ReagendarAsync(long id, string erro, DateTimeOffset proxima, CancellationToken ct = default) =>
        ExecutarAsync(
            """
            update inbox set status = 'Pendente', tentativas = tentativas + 1, ultimo_erro = $erro,
                             proxima_tentativa = $proxima, bloqueado_ate = null
            where id = $id
            """,
            ct, ("$id", id), ("$erro", erro), ("$proxima", Texto(proxima)));

    public Task MarcarMortoAsync(long id, string erro, CancellationToken ct = default) =>
        ExecutarAsync(
            "update inbox set status = 'Morto', tentativas = tentativas + 1, ultimo_erro = $erro, bloqueado_ate = null where id = $id",
            ct, ("$id", id), ("$erro", erro));

    public async Task<SituacaoDoEvento?> ObterAsync(string fornecedor, string eventoId, CancellationToken ct = default)
    {
        await using var c = await AbrirAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "select status, tentativas, ultimo_erro, recebido_em, processado_em from inbox where fornecedor = $f and evento_id = $e";
        cmd.Parameters.AddWithValue("$f", fornecedor);
        cmd.Parameters.AddWithValue("$e", eventoId);
        await using var l = await cmd.ExecuteReaderAsync(ct);
        if (!await l.ReadAsync(ct))
        {
            return null;
        }

        return new SituacaoDoEvento(
            l.GetString(0), l.GetInt32(1), l.IsDBNull(2) ? null : l.GetString(2),
            Data(l.GetString(3)), l.IsDBNull(4) ? null : Data(l.GetString(4)));
    }

    public async Task<IReadOnlyDictionary<string, long>> ContarPorStatusAsync(CancellationToken ct = default)
    {
        await using var c = await AbrirAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "select status, count(*) from inbox group by status";
        await using var l = await cmd.ExecuteReaderAsync(ct);
        var contagem = new Dictionary<string, long>();
        while (await l.ReadAsync(ct))
        {
            contagem[l.GetString(0)] = l.GetInt64(1);
        }

        return contagem;
    }

    public async Task<SqliteConnection> AbrirAsync(CancellationToken ct = default)
    {
        var c = new SqliteConnection(conexao);
        await c.OpenAsync(ct);
        return c;
    }

    /// <summary>ISO 8601 em UTC com largura fixa: a ordem do texto é a ordem do tempo.</summary>
    public static string Texto(DateTimeOffset instante) => instante.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Data(string texto) => DateTimeOffset.Parse(texto, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private async Task ExecutarAsync(string sql, CancellationToken ct, params (string Nome, object Valor)[] parametros)
    {
        await using var c = await AbrirAsync(ct);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (nome, valor) in parametros)
        {
            cmd.Parameters.AddWithValue(nome, valor);
        }

        await cmd.ExecuteNonQueryAsync(ct);
    }
}
