# Auditoria Técnica da API — Listen Mobile

> **Data:** 2026-12-17  
> **Versão da API:** Listen-Api (.NET 11.0, ASP.NET Core Minimal APIs)  
> **Banco:** PostgreSQL + EF Core  
> **Autenticação:** JWT (HS256) + Google OAuth 2.0  

---

## 1. Inventário de Endpoints

### 1.1 Autenticação (`/api/auth`)

| Método | Rota | Autenticação | Descrição |
|--------|------|--------------|-----------|
| POST | `/api/auth/register` | Pública | Cadastro com email/senha + username opcional |
| POST | `/api/auth/login` | Pública | Login email/senha (BCrypt) |
| POST | `/api/auth/google` | Pública | Login com Google ID Token |
| GET | `/api/auth/google/start` | Pública | Inicia fluxo OAuth (retorna redirect HTML para Google) |
| GET | `/api/auth/google/callback` | Pública | Callback OAuth (troca code por token, retorna HTML com deep link `listen://auth?token=...`) |
| GET | `/api/auth/me` | **JWT obrigatório** | Perfil do usuário autenticado |

**DTOs de resposta:**
- `AuthResponse`: `{ accessToken, expiresAtUtc, user: UserProfileResponse }`
- `UserProfileResponse`: `{ id, username, name, displayName, email, avatarUrl?, hasGoogleLinked, hasPassword }`

**Observações:**
- Tokens JWT expiram em **30 dias** (`AuthService.cs:255`). **Não existe refresh token**.
- Google OAuth usa `access_type=offline` mas o backend **não persiste refresh token do Google**.
- Cookie `listen_google_oauth_state` (HttpOnly, SameSite=Lax, 10 min) para CSRF no fluxo OAuth.
- **O fluxo `/auth/google/start` retorna HTML com redirect, não JSON**. Para Android nativo, requer `CustomTab` + deep link `listen://auth`.

---

### 1.2 Catálogo e Busca (`/api/catalog`)

| Método | Rota | Autenticação | Descrição |
|--------|------|--------------|-----------|
| GET | `/api/catalog/trending` | Pública | Top 20 faixas "oficiais" (cache 10 min) |
| GET | `/api/catalog/search?q={query}` | Pública | Busca síncrona (retorna até 24 tracks) |
| GET | `/api/catalog/search/stream?q={query}` | Pública | **SSE** — emite eventos `tracks`, `albums`, `artists`, `done` |
| GET | `/api/catalog/search/overview?q={query}` | Pública | Visão unificada (tracks + albums + artists) |
| GET | `/api/catalog/artist/{name}` | Pública | Perfil do artista (top tracks, álbuns, singles) |
| POST | `/api/catalog/artist/{name}` | Pública | Perfil com seed tracks (para match de biblioteca) |
| GET | `/api/catalog/artist/{name}/albums` | Pública | Discografia via YouTube |
| GET | `/api/catalog/albums/{provider}/{albumId}/tracks` | Pública | Tracks de um álbum (provider=youtube) |
| GET | `/api/catalog/lyrics?title&artist&durationSeconds` | Pública | Letras (lrclib, lyrics.ovh) |
| GET | `/api/catalog/stream/{videoId}?download=1` | Pública | **Proxy de stream** do YouTube (range requests, MP3 convertido opcional) |

**DTOs principais:**
- `YouTubeCatalogTrack` (`YouTubeProvider.cs:25-35`): `{ provider, externalId, title, artist, album, durationSeconds, artworkUrl, streamUrl, trackNumber? }`
- `ArtistProfileResponse` (`CatalogContracts.cs:19-28`): `{ name, subtitle, bannerUrl, avatarUrl, topTracks[], albums[], singles[], libraryTracks[], relatedArtists[] }`
- `RecommendedAlbumResponse` (`RecommendationContracts.cs:20-30`)
- `AlbumTracklistResponse` (`RecommendationContracts.cs:32-36`): `{ status, expectedTracks, tracks[] }`

**Serviços envolvidos:**
- `YouTubeProvider` (YoutubeExplode + yt-dlp para MP3) — busca, metadados, stream
- `TrackRankingService` — ranking, filtragem, deduplicação, trust level
- `CatalogRepositoryService` — persistência de candidatos rankeados no catálogo local (PostgreSQL)
- `Deezer API` — discografia oficial (metadados de álbuns)
- `lrclib.net` / `lyrics.ovh` — letras

**Dependências externas:**
- YouTube (YoutubeExplode, yt-dlp + FFmpeg)
- Deezer API (pública, sem chave)
- ListenBrainz (LB Radio para Track Radio)
- MusicBrainz (resolução de MBID de artista)

**Limitações para mobile:**
- `/stream/{videoId}` faz **proxy no servidor** (Render) — URLs expiram, não são direct links
- Busca SSE (`/search/stream`) exige conexão keep-alive — pode ser problemático em redes móveis instáveis
- Rate limiting do YouTube (circuit breaker) retorna 503 — app deve tratar retry com backoff
- Letras: APIs públicas sem SLA

---

### 1.3 Biblioteca do Usuário (`/api/library` — **JWT obrigatório**)

| Método | Rota | Descrição |
|--------|------|-----------|
| GET | `/api/library/likes` | Tracks curtidas (TrackReferences) |
| POST | `/api/library/likes` | Toggle like (adiciona/remove TrackReference) |
| POST | `/api/library/likes/toggle` | Alias do acima |
| GET | `/api/library/history` | Histórico (últimos 30 — `PlaybackHistoryItem`) |
| POST | `/api/library/history` | Registra play (upsert por provider+externalId) |
| DELETE | `/api/library/history` | Limpa histórico |
| POST | `/api/library/searches` | Loga query de busca (para recomendações) |
| GET | `/api/library/session` | Sessão de playback (current, position, shuffle, repeat, queue) |
| PUT | `/api/library/session` | Salva sessão de playback |

**DTOs:**
- `PlaybackSessionDto` (`RecommendationContracts.cs:43-49`): `{ currentTrack?, positionSeconds, shuffle, repeatMode, queue[] }`
- `YouTubeCatalogTrack` (mesmo do catálogo)

**Persistência:**
- `TrackReferences` — likes (único por user+provider+externalId)
- `PlaybackHistoryItem` — histórico (único por user+provider+externalId, max 30)
- `UserPlaybackSession` — 1 por usuário (JSON para current/queue)
- `UserSearchLogs` — queries de busca

---

### 1.4 Playlists (`/api/playlists` — **JWT obrigatório**)

| Método | Rota | Descrição |
|--------|------|-----------|
| GET | `/api/playlists` | Lista playlists do usuário (resumo) |
| POST | `/api/playlists` | Cria playlist (`CreatePlaylistRequest`) |
| GET | `/api/playlists/{id}` | Detalhe com tracks |
| PATCH | `/api/playlists/{id}` | Atualiza nome/descrição/publicidade |
| DELETE | `/api/playlists/{id}` | Exclui playlist |
| POST | `/api/playlists/{id}/tracks` | Adiciona track (`YouTubeCatalogTrack`) |
| PUT | `/api/playlists/{id}/tracks/reorder` | Reordena (`ReorderPlaylistTracksRequest`) |
| DELETE | `/api/playlists/{id}/tracks/{provider}/{externalId}` | Remove track |

**DTOs:**
- `CreatePlaylistRequest` (`PlaylistContracts.cs:5`): `{ name, description?, isPublic=false }`
- `UpdatePlaylistRequest` (`PlaylistContracts.cs:7`): `{ name, description?, isPublic? }`
- `PlaylistSummaryResponse` (`PlaylistContracts.cs:13-20`)
- `PlaylistDetailResponse` (`PlaylistContracts.cs:22-27`)
- `ReorderPlaylistTracksRequest` (`PlaylistContracts.cs:9`): `{ tracks: TrackKeyDto[] }`
- `TrackKeyDto` (`PlaylistContracts.cs:11`): `{ provider, externalId }`

**Regras:**
- Tracks únicos por playlist (provider+externalId)
- Posição auto-incrementada na adição
- Reorder via mapa de posições
- IsPublic controla visibilidade em perfil público

---

### 1.5 Usuários e Social (`/api/users` + `/api/social`)

| Método | Rota | Auth | Descrição |
|--------|------|------|-----------|
| GET | `/api/users/search?q&offset&limit` | Pública | Busca usuários (username/name prefix) |
| GET | `/api/users/me` | **JWT** | Perfil próprio (via `UserDirectoryService`) |
| GET | `/api/users/{username}` | Pública | Perfil público |
| GET | `/api/users/{username}/top-tracks` | Pública | Top tracks (UserTrackSignals) paginado |
| GET | `/api/users/{username}/likes` | Pública | Likes públicos paginados |
| GET | `/api/users/{username}/playlists` | Pública | Playlists públicas paginadas |
| GET | `/api/users/{username}/followers` | Pública | Seguidores paginados |
| GET | `/api/users/{username}/following` | Pública | Seguindo paginado |
| GET | `/api/users/{username}/follow` | **JWT** | Status de follow |
| POST | `/api/users/{username}/follow` | **JWT** | Seguir usuário |
| DELETE | `/api/users/{username}/follow` | **JWT** | Deixar de seguir |
| GET | `/api/social/tracks/{provider}/{externalId}/followed-likers` | **JWT** | Quem dos seguidos curtiu esta track |

**DTOs:**
- `PublicUserResponse` (`UserContracts.cs:3-8`): `{ username, displayName, avatarUrl?, followersCount, followingCount }`
- `UserSearchResponse` / `UserListResponse` (paginados)
- `FollowedTrackLikersResponse` (`UserContracts.cs:26-28`)

**Limites:**
- Paginação: default 20, max 50 (`UserDirectoryService.cs`, `UserFollowService.cs`)

---

### 1.6 Recomendações e Track Radio (`/api/recommendations` — **JWT obrigatório**)

| Método | Rota | Descrição |
|--------|------|-----------|
| GET | `/api/recommendations` | Home: shelves "Feito para você" + "Radar de Descobertas" + álbuns recomendados |
| GET | `/api/recommendations/track?provider&externalId&limit&exclude&sessionId` | **Track Radio** — recomendações baseadas em seed (ListenBrainz LB Radio) |
| POST | `/api/recommendations/events` | Registra evento de escuta (`RecordListeningEventRequest`) |

**DTOs:**
- `RecommendationsResponse` (`RecommendationContracts.cs:38-41`): `{ shelves[], albums[] }`
- `RecommendationShelfResponse` (`RecommendationContracts.cs:13-18`): `{ id, title, subtitle, tracks[] }`
- `TrackRadioResponse` (`RecommendationEndpoints.cs:210-219`): `{ seed, recommendations[], count, hasMore, source, reason, sessionId, hasCandidatesToProcess, temporarilyUnavailable }`
- `RecordListeningEventRequest` (`RecommendationContracts.cs:5-11`): `{ track, listenedSeconds, totalSeconds, completed, skippedEarly }`

**Fontes:**
- `UserTrackSignals` (plays, completes, skips, likes, playlist adds)
- `UserSearchLogs` (queries recentes)
- Playlists do usuário
- Trending oficial (YouTube)
- **ListenBrainz LB Radio** (Track Radio — requer MusicBrainz MBID do artista seed)

**Cache:**
- Recomendações: cache por usuário + versão (invalida em like/play/playlist add)
- Track Radio: sem cache server-side (stateless por sessionId)

---

### 1.7 Resolução de Playback (`/api/playback` — **pública**)

| Método | Rota | Descrição |
|--------|------|-----------|
| POST | `/api/playback/resolve` | Resolve modalidade de reprodução para uma track |
| POST | `/api/playback/availability` | Verifica disponibilidade (simplificado) |

**Request:** `PlaybackResolveRequest` (`PlaybackResolutionEndpoints.cs:238-246`)
```json
{ "provider", "externalId", "title?", "artist?", "album?", "durationSeconds?", "streamUrl?" }
```

**Response:** `PlaybackResolutionDto` (`PlaybackResolutionEndpoints.cs:248-259`)
```json
{
  "provider", "externalId", "available", "modality",
  "streamUrl?", "embedVideoId?", "expiresAtUtc?",
  "reason?", "downloadAvailable", "downloadReason?"
}
```

**Modalidades (lógica em `PlaybackResolutionEndpoints.cs:28-97`):**
1. **LICENSED STREAM** — `streamUrl` direta válida (http(s), **não** `/api/catalog/stream/`)
2. **YOUTUBE EMBED** — provider=youtube + videoId válido (11 chars)
3. **UNAVAILABLE** — nenhuma das acima

**Regra de validação (`NormalizeDirectLicensedStreamUrl`):**
- Ignora URLs que contenham `/api/catalog/stream/` (proxy interno)
- Aceita apenas HTTP/HTTPS absolutos

**Observação crítica:** O endpoint **não valida direitos de reprodução** — apenas detecta se há videoId YouTube ou URL direta válida. A autorização real ocorre no proxy `/api/catalog/stream/{videoId}` (que pode retornar 403/502). **Não classifique o proxy como `LICENSED STREAM`** — ele é um mecanismo de entrega, não uma garantia de autorização.

---

## 2. DTOs Principais (Resumo)

| DTO | Arquivo | Uso |
|-----|---------|-----|
| `AuthResponse` | `AuthContracts.cs:37-41` | Login/register response |
| `UserProfileResponse` | `AuthContracts.cs:26-35` | `/auth/me`, registro |
| `YouTubeCatalogTrack` | `YouTubeProvider.cs:25-35` | **Ubíquo** — catálogo, biblioteca, playlists, recomendações, queue |
| `ArtistProfileResponse` | `CatalogContracts.cs:19-28` | `/catalog/artist/{name}` |
| `RecommendedAlbumResponse` | `RecommendationContracts.cs:20-30` | Home, artist albums |
| `PlaylistSummaryResponse` | `PlaylistContracts.cs:13-20` | Lista playlists |
| `PlaylistDetailResponse` | `PlaylistContracts.cs:22-27` | Detalhe playlist |
| `PlaybackSessionDto` | `RecommendationContracts.cs:43-49` | Sessão de playback |
| `PlaybackResolutionDto` | `PlaybackResolutionEndpoints.cs:248-259` | `/playback/resolve` |
| `TrackRadioResponse` | `RecommendationEndpoints.cs:210-219` | Track Radio |
| `PublicUserResponse` | `UserContracts.cs:3-8` | Perfis públicos, followers |
| `TrackLyricsResponse` | `CatalogEndpoints.cs:748-750` | Letras |

---

## 3. Autenticação e Autorização

### 3.1 Fluxo Atual
```
┌─────────────┐     POST /auth/login ou /auth/google      ┌─────────────┐
│   Cliente   │ ─────────────────────────────────────────▶ │   Listen-Api │
└─────────────┘ ◀───────────────────────────────────────── └─────────────┘
       │                                            │
       │         { accessToken, expiresAtUtc,       │
       │          user: { id, username, ... } }     │
       ▼                                            ▼
┌─────────────┐                              ┌─────────────┐
│  Armazena   │                              │  JWT HS256  │
│  accessToken│                              │  30 dias    │
└─────────────┘                              └─────────────┘
```

### 3.2 JWT Claims
- `sub` / `nameidentifier`: UserId (Guid)
- `email`: Email do usuário
- `name`: Display name

### 3.3 **Gaps Identificados para Mobile**
| Item | Status | Impacto |
|------|--------|---------|
| **Refresh Token** | ❌ **Ausente** | Token expira em 30d; app precisa relogar ou armazenar credenciais |
| **Revogação de token** | ❌ Ausente | Logout = apenas delete local; token válido até expiração |
| **Device binding** | ❌ Ausente | Nenhum controle de sessões ativas |
| **Google Refresh Token** | ❌ Não persistido | Re-autenticação Google necessária se token expirar |
| **PKCE** | ❌ Não usado | Fluxo OAuth usa `state` cookie only |

### 3.4 Segurança de Dados Pessoais
- **Email**: Nunca exposto em endpoints públicos (apenas `/auth/me` e `/users/me`)
- **PasswordHash**: Apenas no banco, nunca em DTOs
- **GoogleSubjectId**: Interno, não exposto
- **AvatarUrl**: URL do Google (pode expor PII se não proxied)
- **Username**: Público, único, indexado

---

## 4. Catálogo Musical — Mapeamento Completo

### 4.1 Endpoints e Parâmetros

| Endpoint | Parâmetros | Response | Auth |
|----------|------------|----------|------|
| `GET /catalog/trending` | — | `YouTubeCatalogTrack[]` | Não |
| `GET /catalog/search` | `q` (string) | `YouTubeCatalogTrack[]` | Não |
| `GET /catalog/search/stream` | `q` (string) | SSE: `tracks[]`, `albums[]`, `artists[]`, `done` | Não |
| `GET /catalog/search/overview` | `q` (string) | `CatalogSearchOverviewResponse` | Não |
| `GET /catalog/artist/{name}` | `name` (path) | `ArtistProfileResponse` | Não |
| `POST /catalog/artist/{name}` | `name` + `ArtistProfileSeedRequest` | `ArtistProfileResponse` | Não |
| `GET /catalog/artist/{name}/albums` | `name` | `YouTubeAlbumSearchResult[]` | Não |
| `GET /catalog/albums/{provider}/{albumId}/tracks` | `provider`, `albumId`, `artist`, `album` | `AlbumTracklistResponse` | Não |
| `GET /catalog/lyrics` | `title`, `artist`, `durationSeconds?` | `TrackLyricsResponse` | Não |
| `GET /catalog/stream/{videoId}` | `videoId`, `download?` | **Stream binário** (audio/mp4, audio/mpeg) | Não |

### 4.2 Serviços Envolvidos por Endpoint

| Endpoint | Serviços Principais |
|----------|---------------------|
| `/trending` | `YouTubeProvider.SearchDetailedAsync`, `TrackRankingService`, `CatalogRepositoryService.PersistRankedCandidatesAsync` |
| `/search` | `CatalogRepositoryService.GetCachedRankedTracksAsync`, `YouTubeProvider.SearchDetailedAsync`, `TrackRankingService`, `CatalogRepositoryService.PersistRankedCandidatesAsync` |
| `/search/stream` | Paralelo: tracks (cache + YouTube + persist), albums (YouTube), artists (CatalogRepositoryService + YouTube) |
| `/overview` | `YouTubeProvider.SearchOverviewAsync`, `CatalogRepositoryService.SearchCatalogArtistsAsync` |
| `/artist/{name}` | `YouTubeProvider.GetArtistProfileAsync`, `db.UserTrackSignals` (library tracks) |
| `/artist/{name}/albums` | `YouTubeProvider.GetArtistAlbumsAsync` (Deezer + YouTube playlists) |
| `/albums/{provider}/{albumId}/tracks` | `YouTubeProvider.GetAlbumTracksAsync` (Deezer tracklist + YouTube match) |
| `/lyrics` | `YouTubeProvider.GetLyricsAsync` (lrclib, lyrics.ovh) |
| `/stream/{videoId}` | `YouTubeProvider.GetAudioStreamUrlAsync` + `ProxyResolvedStreamAsync` (proxy HTTP) |

### 4.3 Fluxo de Resolução de Fonte (Crítico para Playback)

```
Track (YouTubeCatalogTrack)
    │
    ├─ externalId = videoId (11 chars)
    ├─ streamUrl = "/api/catalog/stream/{videoId}"  ← URL INTERNA (proxy)
    │
    ▼
Cliente chama GET /api/catalog/stream/{videoId}
    │
    ├─ YouTubeProvider.GetAudioStreamUrlAsync(videoId)
    │   └─ YoutubeExplode → URL direta do YouTube (googlevideo.com) — **expira ~6h**
    │
    ├─ ProxyResolvedStreamAsync
    │   ├─ HTTP GET na URL do YouTube (com Range header support)
    │   ├─ Stream response para cliente (proxy)
    │   └─ Retorna 502/503 se YouTube bloquear (403, rate limit)
    │
    └─ Se download=1: yt-dlp + FFmpeg → MP3 192kbps → FileResult
```

**Limitações para ExoPlayer/Media3:**
- URL de stream **não é direct** — passa pelo backend (proxy)
- URL expira (YouTube assina com tempo curto)
- Range requests funcionam **apenas se proxy suportar** (suporta: `ProxyResolvedStreamAsync` copia `Range` header)
- **Não há endpoint que retorne URL direta assinada** para o cliente consumir
- MP3 convertido só via `download=1` (não streaming)
- **Extrair URLs `googlevideo.com` não resolve a questão de autorização** e cria dependência técnica frágil

---

## 5. Playlists e Biblioteca — Operações Disponíveis

| Operação | Endpoint | Status | Persistência |
|----------|----------|--------|--------------|
| Criar playlist | `POST /playlists` | ✅ | `Playlists` table |
| Editar playlist | `PATCH /playlists/{id}` | ✅ | Atualiza `UpdatedAtUtc` |
| Excluir playlist | `DELETE /playlists/{id}` | ✅ | Cascade delete tracks |
| Adicionar track | `POST /playlists/{id}/tracks` | ✅ | `PlaylistTracks` (unique provider+externalId) |
| Remover track | `DELETE /playlists/{id}/tracks/{provider}/{externalId}` | ✅ | |
| Reordenar | `PUT /playlists/{id}/tracks/reorder` | ✅ | Atualiza `Position` |
| Listar playlists | `GET /playlists` | ✅ | |
| Detalhe playlist | `GET /playlists/{id}` | ✅ | Inclui tracks ordenados |
| Curtir track | `POST /library/likes` | ✅ | `TrackReferences` (toggle) |
| Likes do usuário | `GET /library/likes` | ✅ | |
| Histórico | `GET/POST/DELETE /library/history` | ✅ | `PlaybackHistoryItem` (max 30) |
| Sessão playback | `GET/PUT /library/session` | ✅ | `UserPlaybackSession` (JSON) |
| Busca logada | `POST /library/searches` | ✅ | `UserSearchLogs` |

**Limites:**
- Histórico: 30 itens por usuário (hardcoded `LibraryEndpoints.cs:14`)
- Queue na sessão: max 50 tracks (`LibraryEndpoints.cs:232`)
- Playlists: sem limite explícito de tracks (único por playlist+provider+externalId)
- Paginação perfil público: max 50

**Sincronização entre dispositivos:**
- ✅ Likes, histórico, playlists, sessão — **persistidos no backend**
- ❌ **Nenhum mecanismo de sync/merge de conflitos** — última escrita vence
- ❌ **Nenhum versionamento/ETag** — cliente pode sobrescrever dados mais novos

---

## 6. Sistema de Reprodução — Análise Profunda

### 6.1 Identificação de Música
- **Chave primária**: `provider` + `externalId` (ex: `youtube` + `dQw4w9WgXcQ`)
- **Chave canônica (dedup)**: `BuildCanonicalTrackKey(artist, title)` → `normalized(artist)::normalized(title)` (`YouTubeProvider.cs:4092`)
- **CatalogTrackItem**: Entidade normalizada no PostgreSQL (`CatalogTrackItem.CanonicalKey`)

### 6.2 Associação Catálogo ↔ Fonte de Áudio
```
CatalogTrackItem (normalizado)
    │
    ├─ ArtistId → CatalogArtist
    ├─ AlbumId? → CatalogAlbum
    └─ Sources[] → CatalogTrackSource
                      ├─ Provider = "youtube"
                      ├─ ProviderTrackId = videoId
                      ├─ ChannelId, ChannelTitle
                      ├─ TrustLevel (Rejected/HighConfidence/ConfirmedOfficial)
                      ├─ AuthenticityScore, PopularityScore
                      └─ LastVerifiedAtUtc
```

### 6.3 Modalidades de Reprodução (conforme `PlaybackResolutionEndpoints.cs`)

| Modalidade | Condição | StreamUrl | EmbedVideoId | Observação |
|------------|----------|-----------|--------------|------------|
| **LOCAL** | Arquivo local no dispositivo | file:// path | N/A | Não implementado no backend |
| **LICENSED STREAM** | `streamUrl` direta válida (http(s), não `/api/catalog/stream/`) | URL direta | null | Requer autorização confirmada |
| **YOUTUBE EMBED** | provider=youtube + videoId 11 chars válido | null | videoId | Requer YouTube IFrame Player API |
| **UNAVAILABLE** | Nenhuma das acima | null | null | Não reproduzível |

**Regra de validação (`NormalizeDirectLicensedStreamUrl`):**
- Ignora URLs que contenham `/api/catalog/stream/` (proxy interno)
- Aceita apenas HTTP/HTTPS absolutos

**Importante:** A existência do proxy `/api/catalog/stream/{videoId}` **não qualifica** como `LICENSED STREAM`. O proxy é um mecanismo de entrega; a modalidade `LICENSED STREAM` exige uma URL direta autorizada (ex: CDN próprio, provedor licenciado). O YouTube via proxy permanece tecnicamente `YOUTUBE EMBED` ou `UNAVAILABLE` dependendo da autorização.

### 6.4 Expiração e Renovação
- **URL YouTube direta** (googlevideo.com): expira ~6 horas, assinada por IP
- **Proxy `/api/catalog/stream/{videoId}`**: resolve URL fresca a cada request
- **Nenhum endpoint retorna `expiresAtUtc`** — sempre `null` no `PlaybackResolutionDto`
- **Renovação**: cliente deve re-chamar `/playback/resolve` ou `/catalog/stream/{videoId}` em erro 403/410

### 6.5 Respostas de Erro do Proxy
| Cenário | Status | Body |
|---------|--------|------|
| YouTube 429 (rate limit) | 503 | `{ title: "YouTube temporariamente indisponível." }` |
| YouTube 403/404 | 502 | `{ title: "Falha ao obter o áudio do provedor." }` |
| Circuit breaker aberto | 503 | `{ title: "YouTube temporariamente indisponível.", detail: "Tente novamente mais tarde." }` |
| Stream URL nula | 502 | `{ message: "Stream bloqueado (403) ou indisponível no servidor Render." }` |

### 6.6 Metadados Disponíveis para Player
| Campo | Fonte | Disponível em |
|-------|-------|---------------|
| `durationSeconds` | YouTube video duration / Deezer | `YouTubeCatalogTrack`, `CatalogTrackItem` |
| `artworkUrl` | YouTube thumbnail / Deezer cover / Album cover | `YouTubeCatalogTrack`, `CatalogTrackItem.CoverUrl` |
| `title`, `artist`, `album` | YouTube + TrackRankingService parsing | `YouTubeCatalogTrack` |
| `trackNumber` | Deezer tracklist (quando disponível) | `YouTubeCatalogTrack.trackNumber?` |
| `lyrics` (synced/plain) | lrclib / lyrics.ovh | `/catalog/lyrics` endpoint |

### 6.7 **Compatibilidade com Media3/ExoPlayer**

| Requisito Media3 | Status Atual | Gap |
|------------------|--------------|-----|
| `MediaSource` direta (URL autorizada) | ❌ Proxy only | ExoPlayer não pode resolver URL direta autorizada |
| `MediaItem` com metadata | ✅ DTOs têm todos campos | Mapeamento necessário |
| `MediaController` / `MediaSession` | ❌ Backend não expõe | Precisa `MediaLibraryService` no Android |
| Offline download | ⚠️ `download=1` retorna MP3 | Não é streaming; arquivo temporário |
| Live/Streaming detection | ❌ Tudo VOD | YouTube live não suportado |
| DRM | ❌ Não aplicável | YouTube não usa DRM padrão |

**Conclusão:** A arquitetura atual **não permite** Media3 independente consumir streams autorizados diretamente. O Android pode usar o proxy `/api/catalog/stream/{videoId}` como `MediaItem` (funciona com ExoPlayer via `ProgressiveMediaSource` + range requests), mas **não há garantia de autorização** — o proxy pode retornar 403/502 a qualquer momento. `YOUTUBE EMBED` **não roda no ExoPlayer** e exige player separado (WebView + IFrame API), sem garantia de reprodução em segundo plano, tela bloqueada ou controles nativos.

---

## 7. Configurações e Sincronização

### 7.1 Preferências Persistidas no Backend
| Dado | Tabela | Sincronizado |
|------|--------|--------------|
| Volume padrão | ❌ Não existe | — |
| Reduce Motion | ❌ Não existe | — |
| Shuffle/Repeat | `UserPlaybackSession.RepeatMode`, `Shuffle` | ✅ |
| Queue/Position | `UserPlaybackSession.QueueJson`, `PositionSeconds` | ✅ |
| Avatar | `User.AvatarUrl` | ✅ |
| Username/Name | `User.Username`, `User.Name` | ✅ |
| Playlists | `Playlists` + `PlaylistTracks` | ✅ |
| Likes | `TrackReferences` | ✅ |
| Histórico | `PlaybackHistoryItem` | ✅ (últimos 30) |
| Sinais de recomendação | `UserTrackSignals` | ✅ |

### 7.2 Dados Apenas Locais (Desktop)
- Configurações de UI (tamanho janela, tema, atalhos)
- Cache de imagens/artwork local
- Logs de debug
- Posição de scroll em listas

### 7.3 Conflitos Potenciais Multi-device
| Cenário | Comportamento Atual | Risco |
|---------|---------------------|-------|
| Dois dispositivos tocam tracks diferentes | `UserPlaybackSession` sobrescrito (último PUT vence) | Perde queue/position do outro |
| Like no device A, unlike no device B | `TrackReferences` toggle — último vence | Inconsistência temporária |
| Playlist editada em dois devices | `PATCH` + `PUT reorder` — último vence | Perde reordenação de um |
| Histórico limitado a 30 | Inserts concorrentes podem estourar limite | Race condition no trim |

**Mitigação recomendada:** Adicionar `version`/`etag` em `UserPlaybackSession` e `Playlists` para optimistic locking.

---

## 8. Classificação de Compatibilidade Android

| Funcionalidade | Classificação | Justificativa |
|----------------|---------------|---------------|
| **Autenticação** | | |
| Registro email/senha | ✅ COMPATÍVEL | Endpoint padrão, JWT retornado |
| Login email/senha | ✅ COMPATÍVEL | Endpoint padrão |
| Login Google (ID Token) | ✅ COMPATÍVEL | `POST /auth/google` aceita ID Token |
| Login Google (OAuth code flow) | ⚠️ ADAPTAÇÃO NECESSÁRIA | `/auth/google/start` retorna redirect HTML; Android precisa `CustomTab` + deep link `listen://auth` |
| Refresh token | ❌ AUSENTE | Token expira em 30d; sem renovação |
| Logout/revogação | ❌ AUSENTE | Apenas delete local |
| `/auth/me` | ✅ COMPATÍVEL | Retorna perfil completo |
| **Catálogo** | | |
| Busca global (síncrona) | ✅ COMPATÍVEL | `GET /catalog/search?q=` |
| Busca SSE (streaming) | ⚠️ ADAPTAÇÃO NECESSÁRIA | SSE em mobile pode cair; prefere `/search/overview` |
| Busca overview | ✅ COMPATÍVEL | Unificado, paginado |
| Artista (perfil) | ✅ COMPATÍVEL | `GET /catalog/artist/{name}` |
| Artista (álbuns) | ✅ COMPATÍVEL | `GET /catalog/artist/{name}/albums` |
| Álbum (tracks) | ✅ COMPATÍVEL | `GET /catalog/albums/{provider}/{albumId}/tracks` |
| Letras | ✅ COMPATÍVEL | `GET /catalog/lyrics` |
| Stream proxy | ⚠️ ADAPTAÇÃO NECESSÁRIA | Funciona com ExoPlayer (range), mas URL expira; **não é LICENSED STREAM** |
| Track Radio | ✅ COMPATÍVEL | `GET /recommendations/track` |
| Recomendações Home | ✅ COMPATÍVEL | `GET /recommendations` |
| **Biblioteca** | | |
| Likes (toggle/list) | ✅ COMPATÍVEL | Endpoints padrão |
| Histórico (CRUD) | ✅ COMPATÍVEL | Endpoints padrão |
| Sessão playback (save/restore) | ✅ COMPATÍVEL | JSON serializado |
| **Playlists** | | |
| CRUD completo | ✅ COMPATÍVEL | Todos endpoints existem |
| Reorder | ✅ COMPATÍVEL | `PUT /playlists/{id}/tracks/reorder` |
| Público/Privado | ✅ COMPATÍVEL | `isPublic` flag |
| **Social** | | |
| Perfil público | ✅ COMPATÍVEL | `/users/{username}` + sub-endpoints |
| Follow/Unfollow | ✅ COMPATÍVEL | Endpoints padrão |
| Followers/Following | ✅ COMPATÍVEL | Paginados |
| **Playback Resolution** | | |
| `/playback/resolve` | ⚠️ ADAPTAÇÃO NECESSÁRIA | Retorna modalidade mas **não valida autorização real**; proxy pode falhar depois |
| `/playback/availability` | ⚠️ ADAPTAÇÃO NECESSÁRIA | Mesmo problema; só checa videoId |
| **Configurações** | | |
| Volume/Reduce Motion | ❌ AUSENTE | Não existem no backend |
| Sync de sessão | ⚠️ ADAPTAÇÃO NECESSÁRIA | Funciona mas sem conflitos resolution |

---

## 9. Dependências Externas e Riscos

| Dependência | Uso | Risco Mobile |
|-------------|-----|--------------|
| **YouTube (YoutubeExplode)** | Busca, metadados, stream URL | Rate limit agressivo; circuit breaker retorna 503; URLs expiram |
| **yt-dlp + FFmpeg** | MP3 download (`download=1`) | Só no servidor Render; não disponível no cliente |
| **Deezer API** | Discografia oficial, tracklists | Pública, sem chave; pode mudar/ser descontinuada |
| **ListenBrainz (LB Radio)** | Track Radio recomendações | Requer MusicBrainz MBID; rate limited; pode retornar vazio |
| **MusicBrainz** | Resolução Artist MBID | Rate limited (1 req/s); falha → Track Radio desabilitado |
| **lrclib.net / lyrics.ovh** | Letras | Sem SLA; podem falhar |
| **Google OAuth** | Login social | Requer `client_id`/`secret` configurados; redirect URI fixo |

---

## 10. Bloqueadores Identificados para Desenvolvimento Android

| # | Bloqueador | Severidade | Localização no Código |
|---|------------|------------|----------------------|
| 1 | **Sem Refresh Token** — JWT expira em 30d, usuário perde sessão | 🔴 Crítico | `AuthService.cs:255` (expiresAt = +30d), nenhum endpoint de refresh |
| 2 | **Stream proxy only** — Nenhuma URL direta autorizada para ExoPlayer | 🔴 Crítico | `PlaybackResolutionEndpoints.cs:132-157` ignora URLs internas; `CatalogEndpoints.cs:497-522` faz proxy |
| 3 | **Google OAuth fluxo incompleto para mobile** — `/auth/google/start` retorna redirect HTML, não JSON com `authUrl` | 🟡 Alto | `AuthEndpoints.cs:61-122` |
| 4 | **Sem versionamento/ETag em sessão e playlists** — Conflitos multi-device silenciosos | 🟡 Alto | `UserPlaybackSession` (sem version), `Playlists` (sem ETag) |
| 5 | **Track Radio depende de MusicBrainz MBID** — Falha silenciosa se artista não tem MBID | 🟡 Alto | `RecommendationEndpoints.cs:134-143` retorna 503 se `musicbrainz-unavailable` |
| 6 | **Histórico limitado a 30 itens** — Hardcoded, não configurável | 🟢 Médio | `LibraryEndpoints.cs:14` |
| 7 | **Configurações de usuário (volume, reduce motion) inexistentes** | 🟢 Médio | Não implementado |
| 8 | **Avatar URL do Google expõe PII** — Não proxied | 🟢 Médio | `User.AvatarUrl` salvo direto do Google |
| 9 | **Rate limiting YouTube retorna 503 sem Retry-After consistente** | 🟢 Médio | `YouTubeProviderExceptions.cs`, `YouTubeRateLimitCircuit` |

---

## 11. Recomendações de Implementação Futura (Backend)

> **Nota:** Estas são recomendações arquiteturais, **não** implementações atuais. Classificadas por prioridade.

### Necessário para primeiro POC Android
1. **Nenhum** — O JWT de 30 dias é limitação para produção, mas não impede POC.

### Necessário antes de versão pública de produção
1. **Refresh Token Rotation**
   - Novo endpoint `POST /api/auth/refresh`
   - Armazenar refresh token hash no banco (`User.RefreshTokenHash`, expiração, revogação)
   - Access token curto (15-30 min), refresh token longo (30-90 dias)

2. **Direct Stream URL Assinada**
   - Novo endpoint `GET /api/playback/stream-url?videoId=...&ttl=`
   - Retorna URL autorizada com TTL curto + `expiresAtUtc`
   - Permite ExoPlayer direct + renovação proativa

3. **Google OAuth PKCE + JSON**
   - `GET /api/auth/google/start` → retorna `{ authUrl, codeVerifier, state }` (JSON)
   - `POST /api/auth/google/token` → troca `code` + `code_verifier` por tokens
   - Suportar PKCE (RFC 7636)

4. **Versionamento Otimista**
   - Adicionar `Version` (rowversion) em `UserPlaybackSession`, `Playlists`
   - `PUT`/`PATCH` exigem `If-Match` header

### Melhorias futuras
5. **User Settings Table** — Nova tabela `UserSettings` (key-value JSON ou colunas tipadas) para volume, reduce motion, qualidade de stream
6. **Avatar Proxy/CDN** — Proxy `/api/users/avatar/{userId}` ou servir via CDN com signed URLs
7. **Playback Health Check** — Endpoint `GET /api/playback/health/{provider}/{externalId}` → testa se stream responde 200/206
8. **WebSocket para Sync/Realtime** — Novo `/ws` endpoint para sync instantâneo entre devices
9. **Configuração de Histórico** — `UserSettings.historyLimit` para remover hardcode 30
10. **Melhorias de Track Radio** — Fallback quando MusicBrainz MBID indisponível

---

## 12. Conclusões por Categoria

| Categoria | Veredito | Ação Necessária |
|-----------|----------|-----------------|
| **Auth** | Funcional mas incompleto para mobile | Refresh token + PKCE flow para produção |
| **Catálogo** | Rico, bem estruturado | Nenhuma (usar `/overview` em vez de SSE) |
| **Biblioteca** | Completa | Adicionar ETag/version em sessão |
| **Playlists** | Completa | Adicionar ETag em playlist detail |
| **Social** | Completa | Nenhuma |
| **Recomendações** | Completa (incl. Track Radio) | Monitorar dependência ListenBrainz |
| **Playback Resolution** | **Limitação principal** | Expor direct stream URL assinada para produção |
| **Config/Sync** | Parcial | Implementar UserSettings + versionamento |

---

**Documento gerado em:** 2026-12-17  
**Baseado no código:** Commit atual (main branch, working tree clean)  
**Arquivos analisados:** `Program.cs`, `AuthEndpoints.cs`, `CatalogEndpoints.cs`, `PlaybackResolutionEndpoints.cs`, `LibraryEndpoints.cs`, `PlaylistEndpoints.cs`, `UserEndpoints.cs`, `RecommendationEndpoints.cs`, `AuthService.cs`, `CatalogRepositoryService.cs`, `RecommendationService.cs`, `TrackRankingService.cs`, `YouTubeProvider.cs`, `ListenDbContext.cs`, `JwtConfiguration.cs`, Domain entities, Contracts, Migrations.