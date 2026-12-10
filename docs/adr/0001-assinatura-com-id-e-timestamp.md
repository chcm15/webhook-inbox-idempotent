# ADR 0001: assinatura HMAC sobre id, timestamp e corpo

## Contexto

Qualquer um que descubra a URL do receptor consegue mandar requisições. Precisamos saber que a mensagem veio do remetente combinado, que não foi alterada e que não é uma cópia antiga enviada de novo.

## Decisão

Seguimos o formato do Standard Webhooks, uma especificação aberta. O remetente calcula HMAC-SHA256 de `{id}.{timestamp}.{corpo}` com um segredo compartilhado e envia `webhook-id`, `webhook-timestamp` e `webhook-signature: v1,{base64}`.

- O corpo é verificado como bytes crus, antes de qualquer desserialização.
- A comparação usa `CryptographicOperations.FixedTimeEquals`.
- O timestamp precisa estar a no máximo 5 minutos do relógio local, nos dois sentidos.
- O fornecedor pode ter mais de um segredo aceito, o que permite rotação sem perder entregas.

## Consequências

- Trocar o id ou o timestamp invalida a assinatura, então a janela de tempo não pode ser contornada.
- A janela sozinha não barra um replay feito dentro dos 5 minutos. Isso fica com a idempotência (ADR 0002).
- Relógios fora de sincronia por mais de 5 minutos derrubam entregas legítimas. NTP é pré-requisito.
