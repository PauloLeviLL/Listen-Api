# Plano de Correção Técnica — Listen API para Listen Mobile

> **Data:** 2026-12-17  
> **Baseado em:** MOBILE_API_AUDIT.md + MOBILE_API_INVESTIGATION.md  
> **Escopo:** Correções mínimas para integração Android (Media3/ExoPlayer)  
> **Restrição:** Apenas planejamento — sem implementação

---

## Classificação de Prioridade

| Nível | Definição | Prazo |
|-------|-----------|-------|
| **POC** | Necessário para primeiro app Android funcional (player + áudio de teste) | Antes do primeiro build testável |
| **Catálogo Real** | Necessário para integração do catálogo real com identidade validada | Antes de expor catálogo ao Android |
| **Produção** | Necessário para lançamento público multi-usuário | Antes do lançamento |
| **Futuro** | Melhorias de qualidade, não bloqueantes | Pós-lançamento |

---

## 1. Identidade das Faixas

### Problema Confirmado
O endpoint `/api/playback/resolve` **ignora** os parâmetros `Title`, `Artist`, `Album`, `DurationSeconds` do request. A resolução depende apenas de `Provider` + `ExternalId` (ou `StreamUrl`). Não há validação de que o `videoId` corresponde à faixa solicitada.

**Evidência:** `PlaybackResolutionEndpoints.cs:28-97` — parâmetros `Title`, `Artist`, `Album`, `DurationSeconds` declarados no `PlaybackResolveRequest` mas **não utilizados** na lógica de decisão.

### Impacto no Android
- App envia metadados esperados; backend não valida
- Risco de reproduzir vídeo errado se `ExternalId` estiver incorreto no catálogo
- Impossível detectar mismatch título/artista/duração no resolve

### Solução Proposta

#### Validação Obrigatória para Catálogo Real
```csharp
// DTO de entrada com metadados esperados obrigatórios para catálogo
public sealed record PlaybackResolveRequest(
    string Provider,
    string ExternalId,
    string? ExpectedTitle,           // Obrigatório para catálogo real
    string? ExpectedArtist,          // Obrigatório para catálogo real
    int? ExpectedDurationSeconds,    // Obrigatório para catálogo real
    string? StreamUrl
);
```

**Regras de validação:**
- **Áudio de teste (POC):** Resolve sem metadados esperados — funciona independentemente do catálogo
- **Catálogo real:** Requer `ExpectedTitle`, `ExpectedArtist`, `ExpectedDurationSeconds` — validação estrita contra catálogo persistido (`CatalogTrackSources`) ou consulta YouTube
- **Ausência de metadados ≠ incompatibilidade:** Se catálogo não tem metadados para o `ExternalId`, retorna erro explícito (`METADATA_UNAVAILABLE`) — não assume match
- **Incompatibilidade confirmada:** Mismatch título/artista/duração → `UNAVAILABLE` com `Reason="Identity mismatch"`

### Arquivos a Mudar
- `PlaybackResolutionEndpoints.cs` — lógica de validação bifurcada (teste vs catálogo)
- `PlaybackResolveRequest` — campos opcionais mas obrigatórios para catálogo
- `YouTubeProvider.cs` — método `ValidateTrackIdentityAsync(videoId, expectedMetadata)` usando catálogo persistido como fonte primária

### Riscos de Regressão (Desktop)
- Desktop usa `/api/playback/resolve` sem enviar metadados completos hoje
- **Mitigação:** Comportamento atual preservado para requests sem metadados esperados (modo teste). Validação só ativada quando metadados fornecidos.

### Prioridade
**POC** — Validação desabilitada (áudio de teste funciona sem catálogo)  
**Catálogo Real** — Validação obrigatória ativada

### Critérios de Aceitação
- [ ] Request sem metadados esperados → resolve atual (compatibilidade POC)
- [ ] Request com metadados esperados divergentes → `UNAVAILABLE` + `Reason="Identity mismatch"`
- [ ] Request com metadados esperados ausentes no catálogo → erro `METADATA_UNAVAILABLE`
- [ ] Request com metadados esperados compatíveis → resolve normal
- [ ] Teste unitário cobre: match exato, match tolerante duração (±10%), mismatch, metadados ausentes

### Dependências/Dúvidas
- Catálogo persistido (`CatalogTrackSources`) tem cobertura suficiente para validar sem chamada YouTube extra?
- Tolerância de duração: ±10% ou ±15s fixo?
- Como sinalizar "modo catálogo" vs "modo teste" no request? (Presença dos metadados esperados)

---

## 2. Contrato de Reprodução

### Problema Confirmado
Contrato atual (`PlaybackResolutionDto`) tem:
- `ExpiresAtUtc` **sempre `null`** — sem TTL
- `DownloadAvailable: true` para YouTube Embed — **enganoso** (proxy pode falhar)
- `Modality` com 3 valores, mas `LICENSED STREAM` **não existe na prática** (proxy não qualifica)
- Sem distinção entre "proxy autorizado" e "URL temporária autorizada"
- Sem campos para renovação proativa ou erro recuperável vs permanente

**Evidência:** `PlaybackResolutionEndpoints.cs:248-259` + `MOBILE_API_INVESTIGATION.md` seção 2.1

### Impacto no Android
- ExoPlayer não sabe quando URL vai expirar → retry reativo apenas (erro 403/502)
- UI mostra "download disponível" para YouTube Embed → falha silenciosa
- Impossível implementar renovação proativa
- Não distingue erro temporário (rate limit) de permanente (geo-block, removido)

### Solução Proposta

#### Novo Contrato: `PlaybackResolutionResponse` (v2)
```csharp
public sealed record PlaybackResolutionResponse(
    string Provider,                          // "youtube" | "licensed" | "local"
    string ExternalId,                        // videoId ou ID do provedor licenciado
    string TrackId,                           // Identidade composta: "youtube:dQw4w9WgXcQ"
    Modality Modality,                        // Enum: LicensedStream | YouTubeEmbed | Local | Unavailable
    PlaybackSource Source,                    // Mecanismo de reprodução
    ExpirationInfo Expiration,                // Expiração: conhecida, desconhecida, ou sem expiração definida
    Capabilities Capabilities,                // Capacidades suportadas
    IReadOnlyList<PlaybackError> Errors       // Erros e recuperabilidade
);

public enum Modality { LicensedStream, YouTubeEmbed, Local, Unavailable }

public sealed record PlaybackSource(
    string? StreamUrl,           // Para LicensedStream: URL direta autorizada
    string? EmbedVideoId,        // Para YouTubeEmbed: videoId para IFrame API
    string? ManifestUrl,         // Para HLS/DASH futuro
    IDictionary<string, string> RequiredHeaders,  // Headers obrigatórios (Auth, Range, etc.)
    bool SupportsRangeRequests
);

public sealed record ExpirationInfo(
    ExpirationStatus Status,       // Known | Unknown | None
    DateTimeOffset? ExpiresAtUtc   // Preenchido apenas se Status == Known
);

public enum ExpirationStatus { Known, Unknown, None }

public sealed record Capabilities(
    bool CanPlay,                  // Reprodução suportada nesta modalidade
    bool CanSeek,                  // Seek suportado
    bool CanBackgroundPlay,        // Background/lockscreen suportado
    bool CanDownload               // Download offline autorizado (não confundir com reprodução)
);

public sealed record PlaybackError(
    string Code,                   // "RATE_LIMITED" | "GEO_BLOCKED" | "REMOVED" | "UNAUTHORIZED" | "EXPIRED" | "METADATA_UNAVAILABLE"
    string Message,
    bool IsRecoverable,
    TimeSpan? RetryAfter
);
```

**Principais mudanças vs versão anterior:**
- `ExpirationInfo` com `Status` enum — distingue explicitamente: expiração conhecida (`Known` + `ExpiresAtUtc`), desconhecida (`Unknown`), sem expiração definida (`None` para arquivos locais). Não usa `IsKnown=false` para situações diferentes.
- `Capabilities` — separa reprodução, seek, background, download
- `PlaybackSource` — sem `StreamUrl` para LOCAL (reprodução via arquivo do dispositivo)
- `DownloadAvailable` removido do nível raiz → movido para `Capabilities.CanDownload`
- `RenewalPolicy` removido — política de renovação é responsabilidade do cliente baseada em `Expiration` e `Errors`

#### Fontes Autorizadas: Alternativas Possíveis
O requisito é que a fonte seja **autorizada para a modalidade de reprodução oferecida**. Não se estabelece URL assinada como única solução arquitetural.

| Tipo | Descrição | Modalidade Típica | Expiração |
|------|-----------|-------------------|-----------|
| **URL temporária autorizada** | URL direta assinada (JWT/query/CDN token), TTL curto, válida para usuário/sessão | LicensedStream | `Known` |
| **Proxy autorizado** | Endpoint próprio que valida autorização antes de fazer proxy para provedor externo | LicensedStream / YouTubeEmbed | `Known` ou `Unknown` |
| **Proxy atual (não autorizado)** | Entrega bytes sem validar direitos — pode retornar 403/502 a qualquer momento | YouTubeEmbed | `Unknown` |

> **Não recomendado:** Extração de URLs diretas do YouTube (`googlevideo.com`). Viola ToS, instável, sem autorização.
> **Não confundir:** Assinatura de URL ≠ comprovação de direitos de distribuição. A autorização deve vir do provedor de direitos, não da assinatura técnica.

### Arquivos a Mudar
- `PlaybackResolutionEndpoints.cs` — novo response v2 (endpoint versionado ou header)
- `PlaybackResolutionDto.cs` → `PlaybackResolutionResponse.cs` (novo record)
- Novo endpoint: `POST /api/playback/stream-url` (produção, retorna `LicensedStream` com `Expiration.Status=Known`)

### Riscos de Regressão (Desktop)
- Desktop consome `PlaybackResolutionDto` atual
- **Mitigação:** Endpoint versionado (`/api/v2/playback/resolve`) ou header `Accept: application/vnd.listen.playback.v2+json`. Contrato v1 preservado até migração planejada.

### Prioridade
| Item | Prioridade |
|------|------------|
| `Modality` enum + `PlaybackSource` + `Capabilities` | **POC** |
| `ExpirationInfo` com `Status` enum (sem heurística) | **POC** |
| `Errors` detalhados com códigos específicos | **Catálogo Real** |
| Endpoint `/playback/stream-url` (fonte autorizada) | **Produção** |

### Critérios de Aceitação
- [ ] Resolve retorna `Modality` como enum serializado
- [ ] YouTube Embed: `Capabilities = { CanPlay=false (ExoPlayer), CanSeek=false, CanBackgroundPlay=false, CanDownload=false }` + `Errors` explicando limitação
- [ ] Proxy stream: `Modality=YouTubeEmbed`, `Expiration.Status=Unknown`, `Capabilities.CanPlay=true` (via proxy), `CanSeek=true`
- [ ] Erro 403/429/502/503 no proxy → `Errors` com códigos específicos + `IsRecoverable` apropriado
- [ ] Zero campos sem consumidor ou comportamento definido

### Dependências/Dúvidas
- `Capabilities.CanPlay` para YouTubeEmbed = false no ExoPlayer, mas true via WebView — como representar dualidade?

---

## 3. Cache e Falhas

### Problema Confirmado
- Cache de stream URL em `IMemoryCache` (in-process) com **TTL fixo 20 min** (`YouTubeProvider.cs:3429`)
- **Sem invalidação por erro** — 403/410/502 não removem entrada do cache
- Proxy `/api/catalog/stream/{videoId}` reutiliza URL cacheada mesmo após expiração real no YouTube
- Rate limit (429) tratado por circuit breaker global, mas **não invalida cache de stream**
- Retries ilimitados possíveis via `RunSingleFlightAsync` + circuit breaker

**Evidência:** `YouTubeProvider.cs:3372-3433`, `YouTubeRateLimitCircuit.cs`, `CatalogEndpoints.cs:497-640`

### Impacto no Android
- App recebe 403/502 → re-resolve via `/playback/resolve` → mesmo videoId → mesmo cache → loop
- Cache in-process: em produção com múltiplas instâncias, cada instância tem cache próprio → inconsistência
- Sem `Retry-After` propagado consistentemente para Android

### Solução Proposta

#### Invalidação Baseada na Causa Identificada (Não Apenas Código HTTP)

| Cenário | Detecção da Causa | Ação Cache | Erro Retornado |
|---------|-------------------|------------|----------------|
| **URL expirada no YouTube** | Upstream 403/410 + análise de resposta (ex: "Video unavailable", "Signature expired") | **Invalidar** entrada `yt:stream:v4:{videoId}` | `EXPIRED`, `IsRecoverable=true` |
| **Autorização negada (geo-block, private)** | Upstream 403 + resposta indica restrição permanente | **Invalidar** | `GEO_BLOCKED` ou `UNAUTHORIZED`, `IsRecoverable=false` |
| **Rate limit (429)** | Upstream 429 + `Retry-After` header | **Não invalidar** (URL ainda válida) | `RATE_LIMITED`, `IsRecoverable=true`, `RetryAfter` |
| **Falha transitória upstream (502/503)** | 502/503 sem padrão de expiração | **Não invalidar** na 1ª falha; invalidar após 2 falhas consecutivas mesmo videoId | `UPSTREAM_ERROR`, `IsRecoverable=true` |
| **Faixa removida (410 confirmado)** | Upstream 410 + confirmação de remoção (não erro genérico) | **Invalidar** | `REMOVED`, `IsRecoverable=false` |

#### Política de Retry (Backend)
- **Máximo 2 tentativas por request** (single-flight + 1 retry em 429/503 com `Retry-After`)
- **Não repetir resolução indefinidamente** — máximo 2 re-resolves por faixa por sessão no Android
- **Não reutilizar URLs antigas depois de falha** — invalidação força nova resolução

#### Android (Media3/ExoPlayer)
- **NÃO implementar retry genérico de 403 no `HttpDataSource`** — causa loops
- **Renovação no nível do gerenciador de reprodução** (`MediaSession.Callback` / `MediaController` custom command):
  1. ExoPlayer reporta erro via `Player.Listener.onPlayerError`
  2. Gerenciador inspeciona `PlaybackError` do backend (via custom command response ou metadata)
  3. Se `IsRecoverable=true` + `Code=EXPIRED`/`RATE_LIMITED` → dispara `REFRESH_STREAM_URL` custom command
  4. Nova resolução **preserva identidade da faixa** (`TrackId` + `ExternalId` + metadados esperados)
  5. Substitui `MediaItem` na timeline do Media3 (não adiciona novo)
  6. Limite: máximo 2 tentativas de renovação por faixa por sessão

### Arquivos a Mudar
- `YouTubeProvider.cs:3372-3433` — detecção de causa + invalidação seletiva
- `CatalogEndpoints.cs:527-640` — propagar `Retry-After`; análise de resposta upstream para classificar erro
- `YouTubeRateLimitCircuit.cs` — já expõe `RetryAfter` no exception
- Novo: exception types para sinalizar causa (`PlaybackSourceExpiredException`, `PlaybackSourceGeoBlockedException`, etc.)

### Riscos de Regressão (Desktop)
- Desktop usa proxy stream direto; invalidação mais precisa pode aumentar latência inicial
- **Mitigação:** Invalidação apenas em causas confirmadas (expiração, geo-block), não em todos 403/5xx

### Prioridade
**POC** — Detecção causa + invalidação seletiva + propagar `Retry-After`  
**Produção** — Cache distribuído (Redis) para múltiplas instâncias + invalidação coordenada

### Critérios de Aceitação
- [ ] Request proxy com URL expirada (403 + causa "expired") → cache invalidado → próximo request re-resolve no YouTube
- [ ] Request proxy com geo-block (403 + causa "geo") → cache invalidado → erro `GEO_BLOCKED`, `IsRecoverable=false`
- [ ] Header `Retry-After` propagado ao Android em 429/503
- [ ] Android: erro `EXPIRED`/`RATE_LIMITED` → custom command `REFRESH_STREAM_URL` → nova resolução preservando `TrackId` → substitui `MediaItem` → retry
- [ ] Zero loops: máximo 2 renovações por faixa por sessão
- [ ] Cache não invalidado em 429/502/503 transitórios (exceto 2 falhas consecutivas)

### Dependências/Dúvidas
- `IMemoryCache` in-process suficiente para POC single-instance?
- Como coordenar invalidação entre instâncias em produção? (Redis pub/sub)
- Upstream YouTube retorna informações suficientes para classificar 403 consistentemente?

---

## 4. Rate Limit

### Problema Confirmado
Circuit breaker **global por processo** (`YouTubeRateLimitCircuit` singleton em `Program.cs:28`):
- Um usuário/requisição 429 → **todas** operações YouTube bloqueadas para **todos** usuários
- Backoff exponencial local (30s → 5min) quando provider não envia `Retry-After`
- Sem distinção por IP, usuário, endpoint ou prioridade
- Em produção com múltiplas instâncias: cada instância tem circuito próprio → descoordenação

**Evidência:** `YouTubeRateLimitCircuit.cs:17-167`, `Program.cs:28-29,65`

### Impacto no Android
- POC single-instance: baixo impacto (um usuário)
- Produção multi-instância: um usuário 429 derruba YouTube para todos na mesma instância
- Android não sabe se 503 é rate limit ou outro erro → retry cego

### Solução Proposta: Duas Camadas Separadas

#### Camada 1 — Circuit Breaker Global (Proteção do Provedor Externo)
- **Objetivo:** Proteger integração YouTube de saturação
- **Escopo:** Global por instância (ou distribuído se múltiplas instâncias)
- **Gatilho:** 429 do YouTube ou `RequestLimitExceededException`
- **Ação:** Bloqueia **todas** ops YouTube (stream + metadata) por janela de backoff
- **POC:** Manter implementação atual (suficiente single-instance)
- **Produção:** Avaliar se instâncias > 1 justifica circuito distribuído (Redis). Se instância única, global por processo basta.

#### Camada 2 — Rate Limit Individual (Proteção da API contra Abuso)
- **Objetivo:** Limitar requisições por usuário/IP, evitar abuso
- **Escopo:** Por usuário (JWT) ou IP (endpoints públicos)
- **Implementação:** ASP.NET Core `RateLimitPartition` + Redis (produção) ou in-memory (POC)
- **Quotas sugeridas (valores ilustrativos, calibrar em produção):**
  - Stream: 50 req/15min por usuário
  - Metadata (search, artist, album): 200 req/15min por usuário
- **Headers resposta:** `X-RateLimit-Limit`, `X-RateLimit-Remaining`, `X-RateLimit-Reset`
- **Não substitui** circuit breaker global — camadas independentes

#### Limites de Infraestrutura / Quotas Externas
- Quota real YouTube por IP/chave API: **não documentada publicamente**
- Circuit breaker reage ao 429 observado; não conhece limite *a priori*
- Monitorar logs `Perf.Correlation` para calibrar
- **Não inventar quotas, limites ou comportamentos de provedores**

### Arquivos a Mudar
- `YouTubeRateLimitCircuit.cs` — manter para Camada 1 (avaliar distribuição se instâncias > 1)
- Novo: `UserRateLimitService` / middleware para Camada 2
- `Program.cs` — registrar Camada 2
- `CatalogEndpoints.cs` — retornar headers `X-RateLimit-*` (Camada 2)

### Riscos de Regressão (Desktop)
- Desktop faz mais requisições YouTube que mobile (busca SSE, artist profile, albums)
- **Mitigação:** Quotas separadas por tipo de operação (stream vs metadata) na Camada 2

### Prioridade
**POC** — Camada 1 atual mantida (documentar limitação); Camada 2 opcional in-memory  
**Produção** — Camada 2 (por usuário + Redis) obrigatória; Camada 1 distribuída só se instâncias > 1

### Critérios de Aceitação
- [ ] Camada 1: 429 do YouTube abre circuito → todas ops YouTube bloqueadas por janela → `Retry-After` propagado
- [ ] Camada 2: usuário excede quota stream → 429 com headers `X-RateLimit-*`; outros usuários não afetados
- [ ] Camada 1 e 2 independentes: Camada 2 não impede Camada 1 de proteger provedor
- [ ] Instâncias > 1: avaliar circuito distribuído; se instância única, global por processo basta

### Dependências/Dúvidas
- Redis já provisionado? (Render Redis addon)
- Qual quota real do YouTube por IP/chave API? (Pendente informação real)
- Como identificar "usuário" em endpoints públicos (`/catalog/stream`)? (IP? JWT opcional?)
- Número de instâncias planejado para produção?

---

## 5. Sessão e Sincronização

### Problema Confirmado
`UserPlaybackSession` (PK `UserId`, 1 por usuário):
- **Sem versionamento otimista** — sem `version`, `rowVersion`, `xmin`
- `SaveSessionAsync` faz `FirstOrDefaultAsync` → update → `SaveChangesAsync` sem check
- Dois dispositivos: último PUT vence silenciosamente (perde queue/position/shuffle do outro)
- `UpdatedAtUtc` apenas informativo, não usado para concorrência

**Evidência:** `Domain/UserPlaybackSession.cs`, `ListenDbContext.cs:165-175`, `LibraryEndpoints.cs:246-278`

### Impacto no Android
- App Android + Desktop web tocam faixas diferentes → sessão sobrescrita
- Queue/rádio do Android perdida ao abrir Desktop
- Sem conflito detectado → UX confusa (posição errada, queue errada)

### Solução Proposta

#### Campo `Version` (int) + Concorrência Otimista
```csharp
// Domain/UserPlaybackSession.cs
public class UserPlaybackSession
{
    public Guid UserId { get; set; }
    public int Version { get; set; } = 1;
    public string? CurrentTrackJson { get; set; }
    public double PositionSeconds { get; set; }
    public bool Shuffle { get; set; }
    public string RepeatMode { get; set; } = "off";
    public string QueueJson { get; set; } = "[]";
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public User User { get; set; } = null!;
}

// ListenDbContext.cs
entity.Property(ps => ps.Version).IsConcurrencyToken();

// LibraryEndpoints.cs:SaveSessionAsync
// Ler session → incrementar Version → SaveChangesAsync
// Catch DbUpdateConcurrencyException → retornar 409 Conflict
```

**Resposta 409:** Cliente (Android/Desktop) faz GET sessão → merge local + remoto → PUT novamente

**Merge strategy (definir):**
- Position: mais recente (maior `UpdatedAtUtc` ou timestamp cliente)
- Queue: union ordenado (preservar ordem relativa) ou server-wins
- Shuffle/Repeat: client-wins (preferência local)

### Arquivos a Mudar
- `Domain/UserPlaybackSession.cs` — adicionar `Version`
- `Infrastructure/Persistence/ListenDbContext.cs:165-175` — `IsConcurrencyToken()`
- `Endpoints/LibraryEndpoints.cs:246-278` — catch `DbUpdateConcurrencyException` → 409
- Migration: `AddColumn Version INT NOT NULL DEFAULT 1`

### Riscos de Regressão (Desktop)
- Desktop web atual não trata 409 → erro silencioso
- **Mitigação:** Desktop implementa reload da sessão em 409; compatibilidade via header `If-Match: <version>` opcional

### Prioridade
**POC** — Não bloqueia (single-device test)  
**Catálogo Real** — Não bloqueia  
**Produção** — Obrigatório antes do lançamento multi-device

### Critérios de Aceitação (Quando Implementado)
- [ ] Dois PUTs concorrentes → segundo recebe 409 Conflict
- [ ] Android trata 409: GET sessão → merge → PUT novamente
- [ ] Desktop web trata 409: reload sessão
- [ ] Zero perda silenciosa de queue/position

### Dependências/Dúvidas
- Merge strategy: position mais recente? Queue union? Server-wins?
- `QueueJson` max 50 itens — version incrementa a cada save, OK?

---

## 6. Autenticação

### Problema Confirmado
- JWT HS256, expiração **30 dias** fixo (`AuthService.cs:255`)
- **Sem refresh token** — logout = delete local; token válido até expiração
- Google OAuth `access_type=offline` mas **refresh token do Google não persistido**
- Sem revogação de sessão remota
- Sem device binding

**Evidência:** `AuthService.cs:253-279`, `MOBILE_API_INVESTIGATION.md` seção 6

### Impacto no Android
- POC: 30 dias aceitável; usuário reloga manualmente se token expirar
- Produção: inseguro — token roubado válido 30 dias; logout não invalida server-side
- Multi-device: logout em um device não afeta outros

### Solução Proposta

#### POC (Não Bloqueia)
- Manter JWT 30 dias
- Documentar: "Limitação conhecida — refresh token planejado para produção"
- Android armazena token em `EncryptedSharedPreferences` / `DataStore`

#### Produção (Obrigatório)

**Requisitos do Refresh Token:**
- **Hash apropriado para tokens aleatórios de alta entropia:** Diferente de hash de senha. Tokens de 32+ bytes aleatórios → **SHA-256** ou **HMAC-SHA-256 com chave protegida** (armazenamento apenas do hash). Não usar BCrypt/Argon2id para tokens de alta entropia — custo desnecessário. Reservar Argon2id/BCrypt para segredos de baixa entropia (senhas).
- **Rotação atômica:** Cada uso do refresh token invalida o anterior e emite novo (rotation). Transação única.
- **Detecção de reutilização:** Se refresh token já usado aparece novamente → revogar toda cadeia do usuário (possível roubo).
- **Revogação por sessão:** `/auth/revoke-token` invalida refresh token específico (device).
- **Revogação global:** `/auth/revoke-all` invalida todos refresh tokens do usuário.
- **Expiração e limpeza:** Refresh token expira em 30-90 dias. Job periódico limpa tokens revogados/expirados.
- **Concorrência entre refresh requests:** Lock por `UserId` ou `RefreshTokenId` durante rotação — evitar emissão duplicada.

**DeviceId não é mecanismo de autenticação forte:** Identificador de dispositivo para UX (nome, último acesso), não para autenticação. Não confiar em `ANDROID_ID` ou UUID local como fator de segurança.

```csharp
// Nova tabela: UserRefreshToken
public class UserRefreshToken
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string TokenHash { get; set; }  // SHA-256 ou HMAC-SHA-256
    public string DeviceLabel { get; set; }  // UX only: "Pixel 8 - Paulo"
    public DateTime ExpiresAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public string? RevokedReason { get; set; }  // "rotation" | "user_revoke" | "security" | "expired"
    public User User { get; set; } = null!;
}

// Novos endpoints:
POST /api/auth/access-token      // { refreshToken } → { accessToken, expiresAt, newRefreshToken? }
POST /api/auth/revoke-token      // { refreshToken } → invalida sessão específica
POST /api/auth/revoke-all        // JWT obrigatório → invalida todas sessões
GET  /api/auth/sessions          // Lista sessões ativas (deviceLabel, lastUsed, expiresAt)
```

**Access Token Curto + Refresh Longo**
| Token | Expiração | Armazenamento |
|-------|-----------|---------------|
| Access Token (JWT) | 15-30 min | Memória (Android) |
| Refresh Token | 30-90 dias | `EncryptedSharedPreferences` + server hash (SHA-256/HMAC) |

### Arquivos a Mudar
- `AuthService.cs` — `CreateAccessToken` (15-30min) + `CreateRefreshToken` + rotação atômica
- `Domain/UserRefreshToken.cs` — nova entidade
- `ListenDbContext.cs` — `DbSet<UserRefreshToken>`, configuração
- `AuthEndpoints.cs` — novos endpoints `/access-token`, `/revoke-token`, `/revoke-all`, `/sessions`
- Migration: `CreateTable UserRefreshTokens`

### Riscos de Regressão (Desktop)
- Desktop web usa JWT 30d atual; precisa migrar para refresh flow
- **Não impor migração do Desktop antes de definir estratégia de compatibilidade**
- **Mitigação:** Desktop implementa refresh token flow paralelo; cookie httpOnly para refresh token (mais seguro que localStorage). Período de graça com ambos funcionando.

### Prioridade
**POC** — Não bloqueia (manter JWT 30d)  
**Catálogo Real** — Não bloqueia  
**Produção** — Obrigatório antes do lançamento público

### Critérios de Aceitação
- [ ] Access token expira em 15-30 min
- [ ] Refresh token válido 30-90 dias, hash SHA-256/HMAC-SHA-256 no banco
- [ ] `/auth/access-token` rotaciona refresh token atomicamente (invalida anterior, emite novo)
- [ ] Detecção de reutilização → revogação em cascata da cadeia do usuário
- [ ] `/auth/revoke-token` invalida sessão específica
- [ ] `/auth/revoke-all` invalida todas sessões do usuário
- [ ] Job limpeza tokens revogados/expirados
- [ ] Lock concorrência em rotação → zero emissão duplicada
- [ ] Token roubado expira em ≤30 min; refresh token revogável server-side

### Dependências/Dúvidas
- DeviceId para UX: gerado pelo Android (UUID persistido no `DataStore`) — não `ANDROID_ID`
- Como migrar usuários existentes com JWT 30d? (Período de graça + login forçado na próxima abertura)
- Estratégia de compatibilidade Desktop definida antes de impor migração?

---

## 7. Compatibilidade Desktop

### Princípios
- **Preservar contrato atual do Desktop** enquanto migração não for planejada e testada
- **Sem fallback automático** para proxy atual quando fonte autorizada falhar
- Qualquer fallback precisa:
  - Ser autorizado (mesma modalidade ou superior)
  - Ter identidade de faixa validada
  - Ter modalidade compatível com o player
  - Ser explicitamente permitido pela política de reprodução

### Estratégia de Migração
1. **Fase 1:** Endpoint v2 (`/api/v2/playback/resolve`) coexiste com v1. Desktop continua em v1.
2. **Fase 2:** Desktop migra para v2 (testado em staging). Android já em v2.
3. **Fase 3:** v1 depreciado. Proxy mantido apenas para compatibilidade temporária se necessário.
4. **Nenhum fallback silencioso** v2 → proxy. Se fonte autorizada falha → erro explícito → Android decide (retry, pular faixa, notificar usuário).

### Riscos
- Proxy atual pode ser desligado antes do Desktop migrar → quebra Desktop
- **Mitigação:** Proxy mantido até Desktop migrado e validado em produção

---

## Bloqueios por Fase (Explícitos)

| Fase | Condição de Bloqueio |
|------|---------------------|
| **POC** | **Não bloqueado** por limitações de produção. Pode utilizar **áudio de teste autorizado**, sem depender da integração completa com o catálogo real. |
| **Catálogo Real** | **Bloqueado** até implementar **validação obrigatória da identidade das faixas** no resolve. Não expor catálogo ao Android antes disso. |
| **Produção** | **Bloqueado** até implementar todos os controles classificados nesta fase (fonte autorizada, refresh token completo, versionamento sessão, rate limit por usuário, cache distribuído, circuito distribuído se instâncias > 1). |

---

## Resumo Consolidado por Fase

### 🟢 Fase POC (Primeiro Build Android Testável — Player + Áudio de Teste)
| # | Item | Esforço | Bloqueia? |
|---|------|---------|-----------|
| 1 | `Modality` enum + `PlaybackSource` + `Capabilities` no resolve | Baixo | Não |
| 2 | `ExpirationInfo` com `Status` enum (Known/Unknown/None) — sem heurística | Baixo | Não |
| 3 | YouTube Embed: `Capabilities.CanPlay=false` (ExoPlayer) + `Errors` explicativo | Baixo | Não |
| 4 | Detecção causa + invalidação seletiva cache (expirado/geo-block) | Médio | Não |
| 5 | Propagar `Retry-After` ao Android em 429/503 | Baixo | Não |
| 6 | Circuit breaker global (Camada 1) mantido | — | Não |
| 7 | Documentar limitações conhecidas (JWT 30d, sem versionamento, rate limit global, validação identidade desabilitada) | Trivial | Não |

### 🔵 Fase Catálogo Real (Integração do Catálogo com Identidade Validada)
| # | Item | Esforço | Dependência |
|---|------|---------|-------------|
| 1 | Validação identidade faixa obrigatória no resolve (metadados esperados) | Médio | Catálogo persistido |
| 2 | `Errors` detalhados com códigos específicos (`EXPIRED`, `GEO_BLOCKED`, `METADATA_UNAVAILABLE`, etc.) | Baixo | Detecção causa implementada |
| 3 | Rate limit por usuário (Camada 2) in-memory ou Redis | Médio | Decisão Redis |

### 🔴 Fase Produção (Lançamento Público Multi-Usuário)
| # | Item | Esforço | Dependência |
|---|------|---------|-------------|
| 1 | Endpoint `/api/playback/stream-url` (fonte autorizada: URL temporária ou proxy autorizado + `Expiration.Status=Known`) | Alto | Decisão arquitetural |
| 2 | Refresh token (access 15-30min + refresh 90d + rotação atômica + detecção reuso + revogação + hash SHA-256/HMAC) | Alto | Nova tabela + migração |
| 3 | Versionamento otimista `UserPlaybackSession.Version` + 409 handling | Baixo | Migration |
| 4 | Rate limit por usuário (Camada 2) + Redis + headers `X-RateLimit-*` | Médio | Redis provisionado |
| 5 | Cache distribuído stream (Redis) + invalidação coordenada | Médio | Redis |
| 6 | Circuit breaker global distribuído (Camada 1) — **apenas se instâncias > 1** | Médio | Avaliação instâncias |

### 🟡 Fase Futuro (Pós-Lançamento)
| # | Item | Esforço |
|---|------|---------|
| 1 | Suporte HLS/DASH via `ManifestUrl` no `PlaybackSource` | Médio |
| 2 | Download offline real (MP3 convertido) com `Capabilities.CanDownload` confiável | Alto |
| 3 | Webhooks de expiração stream / renovação proativa server-push | Médio |
| 4 | Métricas de qualidade de stream (bitrate, rebuffer, error rate) | Baixo |
| 5 | Suporte a provedores licenciados reais (não YouTube) | Alto |

---

## Riscos de Regressão no Desktop (Consolidado)

| Área | Risco | Mitigação |
|------|-------|-----------|
| `/playback/resolve` v2 | Desktop consome v1 | Versionamento via header `Accept` ou path `/v2/`. v1 preservado até migração planejada. |
| Cache invalidação seletiva | Mais requests YouTube (latência) | Apenas em causas confirmadas (expirado, geo-block). |
| Rate limit Camada 2 | Desktop faz mais requests | Quotas separadas stream vs metadata. |
| Versionamento sessão | Desktop não trata 409 | Desktop implementa reload em 409. |
| Refresh token | Desktop usa JWT 30d | Migração paralela planejada; cookie httpOnly para refresh. Período de graça. |
| Fonte autorizada stream | Desktop usa proxy atual | **Sem fallback automático.** Proxy mantido até Desktop migrado. |

---

## Dúvidas Pendentes (Requer Decisão)

1. **Fonte autorizada stream:** URL temporária assinada (JWT/query/CDN token) vs proxy autorizado vs combinação? (Decisão arquitetural)
2. **Rate limit YouTube real:** Qual quota por IP/chave API? (Pendente informação real de produção)
3. **Merge strategy sessão:** Position mais recente? Queue union? Server-wins?
4. **DeviceId para UX:** UUID persistido no `DataStore` Android (não `ANDROID_ID`).
5. **Migração usuários existentes:** Período de graça + login forçado na próxima abertura.
6. **Estratégia compatibilidade Desktop:** Definir antes de impor migração.
7. **Número de instâncias produção:** Define se circuit breaker global precisa ser distribuído.

---

## Próximo Passo Recomendado

**POC Android de reprodução nativa com Media3 e áudio de teste autorizado.**

O POC deve validar:
- Inicialização do player (ExoPlayer + MediaLibraryService mesmo processo)
- Reprodução e pausa
- Troca de faixa
- Fila e avanço para a próxima faixa
- Retomada após interrupções (chamada, fone desconectado, etc.)
- Recuperação controlada de erros (custom command `REFRESH_STREAM_URL`, máx. 2 tentativas/faixa/sessão)
- Integração com MediaSession e controles do sistema (notification, lockscreen, Assistant)
- Reprodução em segundo plano, **respeitando as limitações da fonte utilizada** (YouTube Embed não garante background/lockscreen)

O POC **não deve depender de**:
- Migração completa de autenticação (mantém JWT 30d)
- Redis (cache in-process + circuit breaker global por processo)
- Versionamento de sessões (single-device test)
- URL assinada obrigatória (usa proxy atual como YouTubeEmbed)
- Integração completa com o catálogo real (usa áudio de teste autorizado, validação identidade desabilitada)

---

## Verificação Final

```bash
git status --short
```
```
?? MOBILE_API_AUDIT.md
?? MOBILE_API_INVESTIGATION.md
?? MOBILE_ARCHITECTURE.md
?? MOBILE_PLAYBACK_SPEC.md
?? MOBILE_API_REMEDIATION_PLAN.md
```

**Confirmado:** Apenas 5 documentos de auditoria/planejamento criados. **Nenhum código, migration, configuração ou contrato modificado.**