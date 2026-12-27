# Especificação de Reprodução — Listen Mobile (Media3/ExoPlayer)

> **Data:** 2026-12-17  
> **Baseado em:** Auditoria da Listen-Api (MOBILE_API_AUDIT.md)  
> **Foco:** Integração AndroidX Media3 (ExoPlayer, MediaLibraryService, MediaController) com backend atual

---

## 1. Arquitetura Media3 Proposta (POC: Mesmo Processo)

```
┌─────────────────────────────────────────────────────────────────────────────┐
│                         LISTEN MOBILE — PLAYER STACK                        │
├─────────────────────────────────────────────────────────────────────────────┤
│                                                                             │
│  ┌──────────────────────────────────────────────────────────────────────┐  │
│  │                     APP PROCESS (Single Process)                     │  │
│  │                                                                       │  │
│  │  ┌──────────────┐    MediaController (in-process)    ┌────────────┐  │  │
│  │  │   UI Layer   │ ◀────────────────────────────────▶ │  Media     │  │  │
│  │  │              │   MediaSession + Commands          │  Session   │  │  │
│  │  │ • ViewModel  │                                    │            │  │  │
│  │  │ • MiniPlayer │                                    │ ┌────────┐ │  │  │
│  │  │ • FullScreen │                                    │ │ExoPlayer│ │  │  │
│  │  │ • Notification                        │          │ │Instance │ │  │  │
│  │  │ • LockScreen                          │          │ └────┬───┘ │  │  │
│  │  └──────────────┘                                    │      │    │  │  │
│  │                                                      │      ▼    │  │  │
│  │                                    ┌─────────────────▼──────┐  │  │
│  │                                    │  MediaSource Resolver  │  │  │
│  │                                    │  (proxy / embed / err) │  │  │
│  │                                    └────────────────────────┘  │  │
│  │                                                                       │  │
│  └──────────────────────────────────────────────────────────────────────┘  │
│                                                                             │
└─────────────────────────────────────────────────────────────────────────────┘
                              │
                              ▼ HTTPS/JSON
┌─────────────────────────────────────────────────────────────────────────────┐
│                         LISTEN-API (Backend)                                │
│  /playback/resolve • /catalog/stream/{videoId} • /recommendations/track    │
└─────────────────────────────────────────────────────────────────────────────┘
```

### Componentes Principais

| Componente | Classe | Responsabilidade |
|------------|--------|------------------|
| **MediaLibraryService** | `ListenMediaLibraryService` | Service de background, expõe `MediaSession`, gerencia `MediaController` |
| **MediaController** | `MediaController` (UI) | Controla playback remoto, observa estado, envia comandos |
| **MediaSession** | `MediaSession` (Service) | Estado de playback, queue, metadata, comandos |
| **ExoPlayer** | `ExoPlayer` (Service) | Decodificação, renderização, buffer |
| **MediaSourceResolver** | `ListenMediaSourceResolver` | Converte `MediaItem` → `MediaSource` (proxy, embed, error) |
| **MediaItem** | `MediaItem` | Metadados da track (title, artist, artwork, streamUrl, extras) |

---

## 2. Integração com MediaLibraryService

### 2.1 Service Declaration (Manifest)

```xml
<!-- AndroidManifest.xml -->
<service
    android:name=".player.ListenMediaLibraryService"
    android:foregroundServiceType="mediaPlayback"
    android:exported="true">
    <intent-filter>
        <action android:name="androidx.media3.session.MediaLibraryService" />
        <action android:name="android.media.browse.MediaBrowserService" />
    </intent-filter>
</service>
```

### 2.2 ListenMediaLibraryService Implementation

```kotlin
// player/ListenMediaLibraryService.kt
class ListenMediaLibraryService : MediaLibraryService() {

    private lateinit var mediaSession: MediaSession
    private lateinit var exoPlayer: ExoPlayer
    private lateinit var mediaSourceResolver: ListenMediaSourceResolver

    override fun onCreate() {
        super.onCreate()

        // ExoPlayer config
        exoPlayer = ExoPlayer.Builder(this)
            .setAudioAttributes(AudioAttributes.Builder()
                .setUsage(C.USAGE_MEDIA)
                .setContentType(C.CONTENT_TYPE_MUSIC)
                .build())
            .setHandleAudioBecomingNoisy(true)
            .build()

        // MediaSource resolver customizado
        mediaSourceResolver = ListenMediaSourceResolver(this, exoPlayer)

        // Session callback
        val sessionCallback = ListenSessionCallback(
            exoPlayer = exoPlayer,
            mediaSourceResolver = mediaSourceResolver,
            apiClient = ApiClient.getInstance(this),
            tokenProvider = TokenProvider.getInstance(this)
        )

        mediaSession = MediaSession.Builder(this, sessionCallback)
            .setId("listen-media-session")
            .setAvailableCommands(
                ConnectionResult.DEFAULT_AVAILABLE_COMMANDS
                    .buildUpon()
                    .addAll(COMMAND_GET_MEDIA_ITEMS, COMMAND_GET_PLAYBACK_STATE)
                    .build()
            )
            .build()

        setMediaLibrarySessionCallback(sessionCallback)
    }

    override fun onGetSession(controllerInfo: MediaController.ControllerInfo): MediaSession? {
        return if (controllerInfo.packageName == packageName || isTrustedController(controllerInfo)) {
            mediaSession
        } else null
    }

    override fun onDestroy() {
        mediaSession.release()
        exoPlayer.release()
        super.onDestroy()
    }

    private fun isTrustedController(info: MediaController.ControllerInfo): Boolean {
        return info.packageName in TRUSTED_PACKAGES
    }

    companion object {
        private const val TRUSTED_PACKAGES = setOf(
            "com.google.android.apps.autos",
            "com.google.android.wearable.app",
            "com.google.android.googlequicksearchbox"
        )
    }
}
```

### 2.3 Session Callback

```kotlin
// player/ListenSessionCallback.kt
class ListenSessionCallback @Inject constructor(
    private val exoPlayer: ExoPlayer,
    private val mediaSourceResolver: ListenMediaSourceResolver,
    private val apiClient: ApiClient,
    private val tokenProvider: TokenProvider
) : MediaSession.Callback() {

    // ===== PLAYBACK COMMANDS =====

    override fun onAddMediaItems(
        session: MediaSession,
        controller: MediaController.ControllerInfo,
        mediaItems: List<MediaItem>
    ): ListenableFuture<MediaSession.Result> {
        return CallbackToFutureAdapter.getFuture { completer ->
            // Queue é gerenciada pelo Media3 timeline
            exoPlayer.addMediaItems(mediaItems)
            completer.set(MediaSession.Result(ResultCode.RESULT_SUCCESS))
        }
    }

    override fun onSetMediaItems(
        session: MediaSession,
        controller: MediaController.ControllerInfo,
        mediaItems: List<MediaItem>,
        startIndex: Int,
        startPositionMs: Long
    ): ListenableFuture<MediaSession.Result> {
        return CallbackToFutureAdapter.getFuture { completer ->
            exoPlayer.setMediaItems(mediaItems, startIndex, startPositionMs)
            completer.set(MediaSession.Result(ResultCode.RESULT_SUCCESS))
        }
    }

    override fun onPlay(session: MediaSession, controller: MediaController.ControllerInfo): ListenableFuture<MediaSession.Result> {
        return CallbackToFutureAdapter.getFuture { completer ->
            exoPlayer.playWhenReady = true
            completer.set(MediaSession.Result(ResultCode.RESULT_SUCCESS))
        }
    }

    override fun onPause(session: MediaSession, controller: MediaController.ControllerInfo): ListenableFuture<MediaSession.Result> {
        return CallbackToFutureAdapter.getFuture { completer ->
            exoPlayer.playWhenReady = false
            completer.set(MediaSession.Result(ResultCode.RESULT_SUCCESS))
        }
    }

    override fun onSeekTo(
        session: MediaSession,
        controller: MediaController.ControllerInfo,
        positionMs: Long
    ): ListenableFuture<MediaSession.Result> {
        return CallbackToFutureAdapter.getFuture { completer ->
            exoPlayer.seekTo(positionMs)
            completer.set(MediaSession.Result(ResultCode.RESULT_SUCCESS))
        }
    }

    override fun onSkipToNext(session: MediaSession, controller: MediaController.ControllerInfo): ListenableFuture<MediaSession.Result> {
        return CallbackToFutureAdapter.getFuture { completer ->
            exoPlayer.seekToNext()
            completer.set(MediaSession.Result(ResultCode.RESULT_SUCCESS))
        }
    }

    override fun onSkipToPrevious(session: MediaSession, controller: MediaController.ControllerInfo): ListenableFuture<MediaSession.Result> {
        return CallbackToFutureAdapter.getFuture { completer ->
            exoPlayer.seekToPrevious()
            completer.set(MediaSession.Result(ResultCode.RESULT_SUCCESS))
        }
    }

    override fun onSetShuffleMode(
        session: MediaSession,
        controller: MediaController.ControllerInfo,
        shuffleMode: Int
    ): ListenableFuture<MediaSession.Result> {
        return CallbackToFutureAdapter.getFuture { completer ->
            exoPlayer.shuffleMode = shuffleMode
            completer.set(MediaSession.Result(ResultCode.RESULT_SUCCESS))
        }
    }

    override fun onSetRepeatMode(
        session: MediaSession,
        controller: MediaController.ControllerInfo,
        repeatMode: Int
    ): ListenableFuture<MediaSession.Result> {
        return CallbackToFutureAdapter.getFuture { completer ->
            exoPlayer.repeatMode = repeatMode
            completer.set(MediaSession.Result(ResultCode.RESULT_SUCCESS))
        }
    }

    // ===== CUSTOM COMMANDS =====

    override fun onCustomCommand(
        session: MediaSession,
        controller: MediaController.ControllerInfo,
        customCommand: SessionCommand,
        args: Bundle
    ): ListenableFuture<MediaSession.Result> {
        return when (customCommand.customAction) {
            CUSTOM_ACTION_RESOLVE_PLAYBACK -> resolvePlaybackCommand(args)
            CUSTOM_ACTION_REFRESH_STREAM_URL -> refreshStreamUrlCommand(args)
            else -> super.onCustomCommand(session, controller, customCommand, args)
        }
    }

    private fun resolvePlaybackCommand(args: Bundle): ListenableFuture<MediaSession.Result> {
        return CallbackToFutureAdapter.getFuture { completer ->
            val trackId = args.getString("trackId") ?: return@getFuture completer.set(MediaSession.Result(ResultCode.RESULT_ERROR))
            val provider = args.getString("provider") ?: "youtube"
            val externalId = args.getString("externalId") ?: trackId

            CoroutineScope(Dispatchers.IO).launch {
                val result = apiClient.resolvePlayback(PlaybackResolveRequest(
                    provider = provider,
                    externalId = externalId
                ))
                if (result.isSuccess) {
                    val resolution = result.getOrThrow()
                    val mediaItem = MediaItemFactory.fromResolution(resolution, trackId)
                    // Substituir item atual na timeline do Media3
                    val currentIndex = exoPlayer.currentMediaItemIndex
                    if (currentIndex != C.INDEX_UNSET) {
                        exoPlayer.replaceMediaItem(currentIndex, mediaItem)
                    }
                    completer.set(MediaSession.Result(ResultCode.RESULT_SUCCESS))
                } else {
                    completer.set(MediaSession.Result(ResultCode.RESULT_ERROR))
                }
            }
        }
    }

    private fun refreshStreamUrlCommand(args: Bundle): ListenableFuture<MediaSession.Result> {
        return CallbackToFutureAdapter.getFuture { completer ->
            val mediaId = args.getString("mediaId") ?: return@getFuture completer.set(MediaSession.Result(ResultCode.RESULT_ERROR))
            CoroutineScope(Dispatchers.IO).launch {
                val currentItem = exoPlayer.getMediaItem(mediaId) // Helper para achar por mediaId
                currentItem?.let { item ->
                    val resolution = apiClient.resolvePlayback(PlaybackResolveRequest(
                        provider = item.mediaMetadata.extras.getString("provider") ?: "youtube",
                        externalId = item.mediaMetadata.extras.getString("externalId") ?: ""
                    )).getOrNull()
                    resolution?.let { res ->
                        val newMediaItem = MediaItemFactory.fromResolution(res, mediaId)
                        exoPlayer.replaceMediaItems(listOf(newMediaItem))
                        if (exoPlayer.currentMediaItem?.mediaId == mediaId) {
                            exoPlayer.prepare()
                        }
                        completer.set(MediaSession.Result(ResultCode.RESULT_SUCCESS))
                    } ?: completer.set(MediaSession.Result(ResultCode.RESULT_ERROR))
                } ?: completer.set(MediaSession.Result(ResultCode.RESULT_ERROR))
            }
        }
    }
}
```

---

## 3. MediaSource Resolver — Fluxo de Resolução de Fontes

### 3.1 Estratégia por Modalidade

```kotlin
// player/ListenMediaSourceResolver.kt
class ListenMediaSourceResolver @Inject constructor(
    private val context: Context,
    private val exoPlayer: ExoPlayer,
    private val apiClient: ApiClient,
    private val tokenProvider: TokenProvider
) : MediaSource.Factory {

    override fun createMediaSource(mediaItem: MediaItem): MediaSource {
        val modality = mediaItem.mediaMetadata.extras.getString("modality") ?: "UNKNOWN"
        val streamUrl = mediaItem.mediaMetadata.extras.getString("streamUrl")
        val embedVideoId = mediaItem.mediaMetadata.extras.getString("embedVideoId")
        val provider = mediaItem.mediaMetadata.extras.getString("provider") ?: "youtube"
        val externalId = mediaItem.mediaMetadata.extras.getString("externalId")

        return when (modality) {
            "LICENSED_STREAM" -> createLicensedStreamSource(streamUrl!!, mediaItem)
            "YOUTUBE_EMBED" -> createYouTubeEmbedSource(embedVideoId!!, mediaItem)
            "LOCAL" -> createLocalSource(mediaItem)
            else -> createUnavailableSource(mediaItem)
        }
    }

    // 1. LICENSED STREAM — URL direta autorizada (ex: CDN próprio, provedor licenciado)
    // NOTA: O proxy /api/catalog/stream/{videoId} NÃO é LICENSED STREAM.
    private fun createLicensedStreamSource(streamUrl: String, mediaItem: MediaItem): MediaSource {
        val mediaItemWithHeaders = mediaItem.buildUpon()
            .setMediaId(mediaItem.mediaId)
            .setHttpHeaders(mapOf(
                "Authorization" to "Bearer ${tokenProvider.getAccessToken().await() ?: ""}",
                "Accept" to "audio/*, */*"
            ))
            .build()

        return ProgressiveMediaSource.Factory(DefaultHttpDataSource.Factory()
            .setUserAgent("ListenMobile/1.0 (Linux; Android) ExoPlayer")
            .setConnectTimeoutMs(15000)
            .setReadTimeoutMs(30000)
        ).createMediaSource(mediaItemWithHeaders)
    }

    // 2. YOUTUBE EMBED — ExoPlayer NÃO reproduz nativamente.
    // Retorna ErrorMediaSource; UI deve detectar e abrir YouTube Player separado.
    private fun createYouTubeEmbedSource(videoId: String, mediaItem: MediaItem): MediaSource {
        return ErrorMediaSource(MediaSource.MediaSourceType.PROGRESSIVE, IOException(
            "YouTube Embed requer YouTube IFrame Player API. Modalidade: YOUTUBE_EMBED, videoId: $videoId"
        ))
    }

    // 3. LOCAL — Arquivos no device (futuro)
    private fun createLocalSource(mediaItem: MediaItem): MediaSource {
        val localPath = mediaItem.mediaMetadata.extras.getString("localPath")
        return if (localPath != null) {
            ProgressiveMediaSource.Factory(DefaultHttpDataSource.Factory())
                .createMediaSource(MediaItem.fromUri(localPath))
        } else {
            createUnavailableSource(mediaItem)
        }
    }

    private fun createUnavailableSource(mediaItem: MediaItem): MediaSource {
        return ErrorMediaSource(MediaSource.MediaSourceType.PROGRESSIVE, IOException("Indisponível: ${mediaItem.mediaId}"))
    }
}
```

### 3.2 MediaItem Construction (Resolution → MediaItem)

```kotlin
// player/MediaItemFactory.kt
object MediaItemFactory {

    // Fábrica principal: usa APENAS o resultado de /playback/resolve
    fun fromResolution(resolution: PlaybackResolutionDto, trackId: String): MediaItem {
        val modality = resolution.modality
        val provider = resolution.provider
        val externalId = resolution.externalId

        val builder = MediaItem.Builder()
            .setMediaId(trackId)
            .setMediaMetadata(MediaMetadata.Builder()
                .setMediaId(trackId)
                .setTitle(resolution.title ?: "")
                .setArtist(resolution.artist ?: "")
                .setAlbumTitle(resolution.album ?: "")
                .setDurationMs((resolution.durationSeconds ?: 0).toLong() * 1000)
                .build())
            .setExtras(buildExtras(resolution))

        when (modality) {
            "LICENSED_STREAM" -> {
                resolution.streamUrl?.let { builder.setUri(it) }
            }
            "YOUTUBE_EMBED" -> {
                // URI placeholder — ExoPlayer não toca; UI usa YouTube Player
                resolution.embedVideoId?.let { builder.setUri("youtube://$it") }
            }
            else -> {
                builder.setUri("unavailable://$trackId")
            }
        }

        return builder.build()
    }

    private fun buildExtras(resolution: PlaybackResolutionDto): Bundle {
        return Bundle().apply {
            putString("provider", resolution.provider)
            putString("externalId", resolution.externalId)
            putString("modality", resolution.modality)
            putString("trackId", resolution.externalId) // ou trackId composto
            resolution.durationSeconds?.let { putInt("durationSeconds", it) }
            resolution.streamUrl?.let { putString("streamUrl", it) }
            resolution.embedVideoId?.let { putString("embedVideoId", it) }
            resolution.expiresAtUtc?.let { putLong("expiresAtUtc", it.toEpochMilli()) }
            putBoolean("downloadAvailable", resolution.downloadAvailable)
            resolution.downloadReason?.let { putString("downloadReason", it) }
        }
    }
}
```

**Regra crítica:** A construção do `MediaItem` **depende exclusivamente** do resultado de `/playback/resolve`. Não há fallback para `track.streamUrl` antigo. Se a resolução retornar `UNAVAILABLE` ou falhar, a reprodução não inicia.

---

## 4. Definição Explícita das Quatro Modalidades

| Modalidade | Definição | Backend Atual | ExoPlayer | Android Implementation |
|------------|-----------|---------------|-----------|------------------------|
| **LOCAL** | Arquivo de áudio no armazenamento do dispositivo (MediaStore, downloads) | ❌ Não implementado | ✅ `ProgressiveMediaSource` (file://) | Room + MediaStore, sync download |
| **LICENSED STREAM** | Fonte de áudio autorizada para distribuição, URL direta (HTTPS) com token/assinatura, compatível com reprodução nativa | ❌ Não existe (proxy não conta) | ✅ `ProgressiveMediaSource` + Range | Requer endpoint `/playback/stream-url` no backend |
| **YOUTUBE EMBED** | Reprodução via mecanismo oficial do YouTube (IFrame Player API), **fora do ExoPlayer** | ✅ `videoId` no `/playback/resolve` | ❌ **Não suportado** | WebView + IFrame API; **sem background, lockscreen, controles nativos garantidos** |
| **UNAVAILABLE** | Nenhuma fonte válida ou autorizada | ✅ Retorna `available=false` | N/A | UI mostra erro, pula para próxima |

### 4.1 LICENSED STREAM — O que FALTA no Backend Atual

O proxy `/api/catalog/stream/{videoId}`:
- Entrega bytes de áudio (funciona tecnicamente com ExoPlayer via `ProgressiveMediaSource`)
- Suporta Range requests (seek funcional)
- **MAS**: não garante autorização de distribuição; pode retornar 403/502 a qualquer momento
- **NÃO** retorna `expiresAtUtc`
- **NÃO** é URL direta assinada com TTL controlado

Para classificar como `LICENSED STREAM`, o backend precisaria expor:
```
GET /api/playback/stream-url?videoId=...&ttl=3600
→ { streamUrl: "https://cdn-autorizado.com/...", expiresAtUtc: "...", signature: "..." }
```

### 4.2 YOUTUBE EMBED — Limitações Reais

- **Não roda no ExoPlayer** — requer `YouTubePlayerView` (WebView + IFrame API)
- **Reprodução em segundo plano**: não garantida (depende de política do YouTube/OS)
- **Tela bloqueada / lockscreen**: controles não nativos
- **MediaSession / MediaController**: não integra com timeline do Media3
- **Queue / Shuffle / Repeat**: gerenciamento separado, não unificado

**Não prometa paridade de funcionalidades** entre `YOUTUBE EMBED` e `LICENSED STREAM`.

### 4.3 Proxy Atual — Uso Pragmático para POC

Para POC, o app **pode** usar o proxy como `MediaItem` (modalidade tratada como "proxy stream"), ciente de que:
- Funciona com `ProgressiveMediaSource` + Range
- Pode falhar com 403/502 (rate limit, geo-block, expiração)
- Requer monitoramento ativo de erros e re-resolução via `/playback/resolve`

---

## 5. Regras de Resolução e Fallback

### 5.1 Fluxo Obrigatório

```
1. App quer tocar Track T
   │
   ▼
2. Chama POST /api/playback/resolve { provider, externalId }
   │
   ├─► LICENSED_STREAM → Cria MediaItem com streamUrl → ExoPlayer toca
   │
   ├─► YOUTUBE_EMBED   → Cria MediaItem com embedVideoId → UI abre YouTube Player
   │
   └─► UNAVAILABLE     → Erro para UI; NÃO tenta track.streamUrl antigo
```

### 5.2 Regras Rígidas

| Regra | Descrição |
|-------|-----------|
| **R1** | Resolução **sempre** via `/playback/resolve` antes de tocar |
| **R2** | Falha na resolução = **não toca**; não cai para `track.streamUrl` |
| **R3** | Identidade da faixa (provider + externalId) **validada** no resolve |
| **R4** | `streamUrl` do catálogo é **apenas metadado legado**; não autoriza reprodução |
| **R5** | URL expirada (403/410/502) → re-resolve via `/playback/resolve`; não reusa URL velha |
| **R6** | Correspondência título/artista/duração **não é relaxada** para permitir fallback |

---

## 6. Tratamento de URLs Expiradas

### 6.1 Detecção e Renovação

```kotlin
// player/StreamUrlMonitor.kt
class StreamUrlMonitor @Inject constructor(
    private val apiClient: ApiClient,
    private val tokenProvider: TokenProvider
) {
    private val urlCache = LruCache<String, CachedUrl>(50)

    data class CachedUrl(
        val url: String,
        val expiresAt: Instant?,
        val resolvedAt: Instant = Instant.now()
    )

    fun getValidStreamUrl(trackId: String): String? {
        val cached = urlCache[trackId]
        return if (cached != null && (cached.expiresAt == null || cached.expiresAt > Instant.now().plusSeconds(300))) {
            cached.url
        } else {
            urlCache.remove(trackId)
            null
        }
    }

    suspend fun resolveAndCache(trackId: String, provider: String, externalId: String): String? {
        getValidStreamUrl(trackId)?.let { return it }

        val resolution = apiClient.resolvePlayback(PlaybackResolveRequest(
            provider = provider,
            externalId = externalId
        )).getOrNull()

        val streamUrl = resolution?.streamUrl ?: return null
        val expiresAt = resolution.expiresAtUtc
        urlCache.put(trackId, CachedUrl(streamUrl, expiresAt))
        return streamUrl
    }
}
```

### 6.2 Renovação Reativa (ExoPlayer Listener)

```kotlin
// player/ListenSessionCallback.kt (continuação)
private val streamErrorListener = object : Player.Listener {
    override fun onPlayerError(error: PlaybackException) {
        if (isStreamUrlExpired(error)) {
            refreshCurrentStreamUrl()
        }
    }

    override fun onPlaybackSuppressionReasonChanged(reason: Int) {
        if (reason == Player.PLAYBACK_SUPPRESSION_REASON_TRANSIENT) {
            checkAndRefreshIfNeeded()
        }
    }
}

private fun isStreamUrlExpired(error: PlaybackException): Boolean {
    return error.errorCode == PlaybackException.ERROR_CODE_IO
        && error.cause is HttpDataSource.HttpDataSourceException
        && (error.cause as HttpDataSource.HttpDataSourceException).responseCode in setOf(403, 410, 502)
}

private suspend fun refreshCurrentStreamUrl() {
    val currentItem = exoPlayer.currentMediaItem ?: return
    val trackId = currentItem.mediaMetadata.extras.getString("trackId") ?: return
    val provider = currentItem.mediaMetadata.extras.getString("provider") ?: "youtube"
    val externalId = currentItem.mediaMetadata.extras.getString("externalId") ?: return

    val newUrl = streamUrlMonitor.resolveAndCache(trackId, provider, externalId)
    newUrl?.let { url ->
        val newMediaItem = currentItem.buildUpon().setUri(url).build()
        exoPlayer.replaceMediaItem(exoPlayer.currentMediaItemIndex, newMediaItem)
        exoPlayer.prepare()
    }
}
```

---

## 7. Gerenciamento de Fila — Fonte de Verdade: Media3 Timeline

**Não duplicar estado de fila no QueueManager.** A timeline do `ExoPlayer` / `MediaSession` é a fonte de verdade.

```kotlin
// player/PlaybackQueueHelper.kt — Apenas helpers, não estado
object PlaybackQueueHelper {

    fun getQueueSnapshot(controller: MediaController): List<MediaItem> {
        return controller.queue
    }

    fun getCurrentMediaItem(controller: MediaController): MediaItem? {
        return controller.currentMediaItem
    }

    // Persistência para restore: serializa mediaIds da timeline
    suspend fun saveQueueForRestore(controller: MediaController, sessionRepo: PlaybackSessionRepository) {
        val queue = controller.queue.map { it.mediaId }
        val current = controller.currentMediaItem?.mediaId
        val position = controller.playbackState.currentPosition
        val shuffle = controller.shuffleMode
        val repeat = controller.repeatMode

        sessionRepo.saveQueue(PlaybackSessionDto(
            currentTrackId = current,
            positionSeconds = position / 1000.0,
            shuffle = shuffle == Player.SHUFFLE_MODE_ALL,
            repeatMode = when (repeat) {
                Player.REPEAT_MODE_OFF -> "off"
                Player.REPEAT_MODE_ONE -> "one"
                Player.REPEAT_MODE_ALL -> "all"
                else -> "off"
            },
            queue = queue
        ))
    }
}
```

**Restauração no Service:**
```kotlin
// No ListenSessionCallback.onCreate ou onAddMediaItems inicial
override fun onAddMediaItems(...) {
    // Se restauração, itens já vêm do controller
    // Não manter QueueManager separado
}
```

---

## 8. Eventos e Estados (Media3 → UI)

### 8.1 State Flow no ViewModel

```kotlin
// presentation/viewmodel/PlayerViewModel.kt
@HiltViewModel
class PlayerViewModel @Inject constructor(
    private val mediaController: MediaController
) : ViewModel() {

    val uiState: StateFlow<PlayerUiState> = MutableStateFlow(PlayerUiState()).stateIn(
        scope = viewModelScope,
        started = SharingStarted.WhileSubscribed(5000),
        initialValue = PlayerUiState()
    )

    init {
        observeMediaSession()
    }

    private fun observeMediaSession() {
        viewModelScope.launch {
            mediaController.playbackState
                .distinctUntilChanged()
                .collect { state ->
                    _uiState.update { it.copy(
                        playbackState = mapPlaybackState(state),
                        position = state.currentPosition,
                        duration = state.duration,
                        bufferedPosition = state.bufferedPosition
                    ) }
                }
        }

        viewModelScope.launch {
            mediaController.mediaMetadata
                .distinctUntilChanged()
                .collect { metadata ->
                    _uiState.update { it.copy(
                        currentTrack = metadata?.let { Track.fromMediaMetadata(it) },
                        artworkUrl = metadata?.artworkUri?.toString()
                    ) }
                }
        }

        viewModelScope.launch {
            mediaController.queue
                .distinctUntilChanged()
                .collect { queue ->
                    _uiState.update { it.copy(queue = queue.map { Track.fromMediaItem(it) }) }
                }
        }
    }

    // Comandos UI → MediaController
    fun play() = mediaController.play()
    fun pause() = mediaController.pause()
    fun seekTo(pos: Long) = mediaController.seekTo(pos)
    fun skipNext() = mediaController.fastForward()
    fun skipPrevious() = mediaController.rewind()
    fun setShuffle(enabled: Boolean) = mediaController.setShuffleMode(
        if (enabled) Player.SHUFFLE_MODE_ALL else Player.SHUFFLE_MODE_NONE
    )
    fun setRepeat(mode: Int) = mediaController.setRepeatMode(mode)
}
```

### 8.2 UI State

```kotlin
// presentation/player/PlayerUiState.kt
data class PlayerUiState(
    val currentTrack: Track? = null,
    val playbackState: PlaybackState = PlaybackState.IDLE,
    val position: Long = 0,
    val duration: Long = 0,
    val bufferedPosition: Long = 0,
    val queue: List<Track> = emptyList(),
    val artworkUrl: String? = null,
    val error: String? = null,
    val isLoading: Boolean = false
) {
    val progress: Float get() = if (duration > 0) position.toFloat() / duration else 0f
    val bufferedProgress: Float get() = if (duration > 0) bufferedPosition.toFloat() / duration else 0f
}

enum class PlaybackState { IDLE, BUFFERING, PLAYING, PAUSED, ENDED, ERROR }
```

---

## 9. Reprodução em Segundo Plano

### 9.1 Foreground Service (MediaLibraryService gerencia)

```kotlin
// MediaLibraryService automaticamente:
// - Inicia foreground service com notification ao tocar
// - Atualiza notification com metadata (title, artist, artwork)
// - Adiciona actions: play/pause, next, previous
// - Mantém wake lock parcial durante playback

// Customização da notificação (opcional):
class ListenMediaLibraryService : MediaLibraryService() {
    override fun onCreate() {
        super.onCreate()
        setMediaNotificationProvider(ListenMediaNotificationProvider(this))
    }
}
```

### 9.2 Controles Externos

MediaSession expõe comandos padrão: `onPlay`, `onPause`, `onSeekTo`, `onSkipToNext`, `onSkipToPrevious`, `onSetShuffleMode`, `onSetRepeatMode`. Android Auto, Wear, Assistant, lockscreen usam esses callbacks automaticamente.

---

## 10. Limitações Atuais do Backend (Impacto Real)

| Limitação | Impacto no Android | Workaround POC | Requer Backend? |
|-----------|-------------------|----------------|-----------------|
| **Sem direct stream URL** | ExoPlayer usa proxy (latência extra, depende do servidor Render) | `ProgressiveMediaSource` com proxy URL | **SIM** — endpoint `/playback/stream-url` |
| **URL expira (~6h)** | Precisa monitorar erros 403/410 e re-resolver | `StreamUrlMonitor` + refresh automático | **SIM** — `expiresAtUtc` no response |
| **YouTube Embed não toca no ExoPlayer** | Precisa WebView/YouTube Player separado | `YouTubePlayerManager` (WebView) | **SIM** — direct URL assinada |
| **Sem refresh token** | Sessão expira em 30d → re-login forçado | Aceitar para POC; credenciais inseguras | **SIM** — `/auth/refresh` |
| **Sem versionamento fila/sessão** | Conflitos multi-device silenciosos | Última escrita vence | **SIM** — `version` field |
| **Rate limit YouTube → 503** | Playback falha, retry manual | `RetryInterceptor` + backoff | Parcial — backend tem circuit breaker |
| **Histórico hardcoded 30** | Não configurável | Aceitar limite | Baixo — `UserSettings` |
| **Avatar URL expõe PII** | Privacy risk | Proxy ou CDN | Baixo — `/users/avatar/{id}` |

---

## 11. Requisitos para Reprodução Segura e Autorizada

### 11.1 Checklist de Segurança (Backend Atual)

- [x] **Autenticação em requests de stream**: `Authorization: Bearer <token>` no `HttpDataSource`
- [x] **Proxy backend valida origem**: `Referer: https://www.youtube.com/` (`CatalogEndpoints.cs:542`)
- [x] **Rate limiting por IP/usuário** (`Program.cs:133-150`)
- [x] **Circuit breaker YouTube** (`YouTubeRateLimitCircuit`)
- [x] **Headers CORS controlados** (`Program.cs:188-196`)

### 11.2 Gaps para Produção

- [ ] **URL assinada com TTL curto** — evita hotlinking (requer `/playback/stream-url`)
- [ ] **Device binding** — refresh token vinculado a device (requer `/auth/refresh`)
- [ ] **Revogação de sessão** — logout remoto invalida tokens (requer `/auth/refresh` + revogação)
- [ ] **Validação de correspondência** — backend confirma que videoId corresponde ao título/artista/duração

### 11.3 Fluxo Seguro Recomendado (Quando Backend Suportar)

```
1. App solicita /playback/stream-url?videoId=X&ttl=3600
2. Backend gera URL autorizada com expiração 1h + assinatura
3. Backend retorna { streamUrl, expiresAtUtc, signature }
4. ExoPlayer toca direct streamUrl (sem proxy)
5. 5 min antes de expirar → app renova via /playback/stream-url
6. Se 403/410 → app renova imediatamente e troca MediaItem (seamless)
```

---

## 12. Testes de Reprodução (Critérios de Aceite)

| Cenário | Critério | Como Testar |
|---------|----------|-------------|
| **Play track via proxy** | Inicia < 5s, seek funcional | `MediaController.play()` → `PlaybackState.PLAYING` |
| **Seek** | Resposta < 500ms, áudio contínuo | `seekTo(position)` em vários pontos |
| **Queue next/prev** | Transição suave, metadata atualizada | `fastForward()`/`rewind()` |
| **Background playback** | Continua com tela desligada, notification visível | Lock screen, Home, Assistant |
| **Network change (WiFi→4G)** | Reconecta automaticamente, sem crash | Desligar WiFi durante playback |
| **URL expira (simulado 403)** | Auto-refresh, playback retoma < 5s | Mock backend 403, observar `onPlayerError` |
| **YouTube Embed fallback** | UI abre YouTube Player, não crash | Track com `modality=YOUTUBE_EMBED` |
| **Shuffle/Repeat** | Estado persistido, restaurado ao reabrir | Toggle, kill app, reabrir |

---

## 13. Métricas e Observabilidade

```kotlin
// player/PlaybackAnalytics.kt
class PlaybackAnalytics @Inject constructor(
    private val firebaseAnalytics: FirebaseAnalytics
) {
    fun logPlayStart(track: Track, modality: String) {
        firebaseAnalytics.logEvent("play_start", bundleOf(
            "track_id" to track.id.toString(),
            "provider" to track.provider,
            "modality" to modality,
            "duration_seconds" to track.duration.inWholeSeconds()
        ))
    }

    fun logPlayEnd(track: Track, playedMs: Long, completed: Boolean, error: String?) {
        firebaseAnalytics.logEvent("play_end", bundleOf(
            "track_id" to track.id.toString(),
            "played_ms" to playedMs,
            "completed" to completed,
            "error" to error ?: "none"
        ))
    }

    fun logStreamUrlRefresh(track: Track, reason: String) {
        firebaseAnalytics.logEvent("stream_url_refresh", bundleOf(
            "track_id" to track.id.toString(),
            "reason" to reason
        ))
    }
}
```

---

## 14. Resumo de Decisões de Implementação

| Decisão | Escolha | Justificativa |
|---------|---------|---------------|
| **MediaLibraryService process** | Mesmo processo (POC) | Simplifica IPC, estabilidade suficiente para POC |
| **MediaSource resolver** | Custom `ListenMediaSourceResolver` | Separa modalidades, erro controlado para YOUTUBE_EMBED |
| **YouTube Embed** | WebView + IFrame API | ExoPlayer não suporta; API nativa deprecated |
| **Queue state** | Media3 timeline (não duplicar) | Fonte única de verdade, evita inconsistência |
| **Stream URL refresh** | Reativo (onError) + cache curto | Simples para POC; proativo quando backend tiver `expiresAtUtc` |
| **Offline actions** | Room `PendingAction` + WorkManager | Quando necessário (fase 9+) |
| **Analytics** | Firebase Analytics | Padrão Android, gratuito |
| **Image loading** | Coil (Compose) | Kotlin-first, integração nativa |

---

**Documento gerado em:** 2026-12-17  
**Versão:** 2.0  
**Baseado em:** MOBILE_API_AUDIT.md v2 + Media3 1.4.0 docs