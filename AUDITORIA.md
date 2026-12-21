# Auditoria de concorrência e confiabilidade
## PS3 Discord Rich Presence · 18 de novembro de 2026

**Base auditada** `E:\Repositories\C#\PS3-Discord-Rich-Presence` · commit `cf07c7049e192e43fa24ea24cffafde99e70766b`. Conferi os 27 arquivos rastreados contra os objetos do commit, normalizando as quebras de linha dos arquivos de texto. Os caminhos e as linhas nos achados apontam para essa base. A pasta `PS3-Discord-Rich-Presence` desta entrega contém os módulos completos corrigidos e os testes.

## Fase 1 · Arquitetura do código original

### Entradas, saídas e limites entre processos

| Origem | Caminho e ponto de entrada | Efeito |
|---|---|---|
| Windows / WPF | `App.xaml` → ponto de entrada gerado pelo WPF → `App.OnStartup` em `App.xaml.cs` | No dispatcher, lê a configuração, cria a bandeja conforme a preferência e agenda duas tarefas no pool. `MainWindow.xaml` e seu construtor existem, mas o startup original não exibe a janela. |
| Editor ou outra instância | `Services/ConfigService.cs` · `ReadJson`, `WaitIpChange` | Cria e lê `PS3config.json` ao lado do executável. O arquivo é a fronteira de concorrência com o editor e outros processos. `Models/Config.cs` guarda IP, ClientId, intervalos e opções. |
| Registro do usuário | `Services/StartupService.cs` · `TaskVerification` | Consulta, grava ou exclui o valor `PS3DiscordRichPresence` em `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. A preferência afeta o próximo logon. |
| Console PS3 / HTTP | `Services/WebManService.cs` · `IsPS3OnlineAsync`, `GetHtmlAsync`, `GetGameInfoAsync` | Envia GET à raiz do console e a `/cpursx.ps3?/sman.ps3`. O segundo endpoint fornece o HTML de título, XMB e sensores. O timeout original deste cliente é de 5 s. |
| HTML do console | `Services/HtmlParserService.cs` · `Parse`, `ParseGameType`, `ParseGame`, `ParseTemperatures` | Constrói uma árvore HtmlAgilityPack e preenche `Models/GameInfo.cs` com nome, ID, temperaturas e indicadores de XMB/multiMAN. |
| GameTDB / HTTPS | `Services/GameImageService.cs` · `GetImageAsync` | Consulta até vinte regiões em `art.gametdb.com/ps3/cover/{região}/{id}.jpg`. Retorna uma URL ou a chave de imagem do Discord. |
| Discord Desktop / IPC local | `Services/DiscordService.cs` · `ConnectPipe`, `Send`, `Receive`, `Update`, `ClearActivity` | Abre os pipes `discord-ipc-0` a `discord-ipc-9`. O protocolo usa opcode e comprimento em little-endian, seguidos de dados. Os comandos associam a atividade ao PID do aplicativo. |
| Explorer, usuário e SO | `Helpers/IconHelper.cs` · `GetTrayIcon`; `App.UpdateTrayTooltip`, evento de clique e `App.OnExit` | Carrega `Resources/ps.ico` do assembly. A bandeja recebe mensagens da Shell, exibe texto e oferece a ação Sair. |
| Build e publicação | `PS3DiscordRichPresence.sln`, `PS3DiscordRichPresence.csproj`, `.github/workflows/release.yml` | O GitHub Actions restaura pelo NuGet e, em push para master, publica um executável win-x64 autocontido e uma release. README, licença, .gitignore e metadados do Rider completam a árvore versionada. O SQLite aparece no projeto e nunca é chamado pelo aplicativo. |

### Estado compartilhado e ciclo de vida

| Estado original | Produtor e leitores | Consequência para a auditoria |
|---|---|---|
| `App._cts` e seu token | UI cria e cancela; duas tarefas usam | O cancelamento alcança os atrasos, mas não as chamadas HTTP nem o I/O síncrono do pipe. O startup descarta as referências às tarefas. |
| `_discord`, `DiscordService._pipe`, `_webMan` | `MainAsync` inicializa; a tarefa da bandeja lê | Uma referência pode existir antes de o handshake terminar. A propriedade de conexão física e o estado do protocolo representam momentos diferentes. |
| `_currentGame` | O polling substitui a referência; a bandeja lê o campo várias vezes | O parser constrói o objeto antes de publicá-lo. O problema é combinar leituras e sondagens de instantes diferentes, inclusive durante troca de jogo. |
| `_trayIcon` e seu HICON, menu e handlers | UI cria/descarta; a tarefa de tooltip enfileira acesso no dispatcher | O ciclo de vida do trabalho enfileirado precisa terminar antes do descarte. O ícone de desenho tem proprietário próprio. |
| Dois `HttpClient`, respostas HTTP e pipe | Os serviços os criam; o worker e a bandeja usam o serviço webMAN | Compartilhar um HttpClient é suportado. Esta auditoria distingue esse compartilhamento do descarte de respostas e da duplicação de sondagens. |
| `oldGame`, `oldTime`, `state`, contagem de falhas | Variáveis locais do polling | Não há duas threads mutando essas variáveis no fluxo original. A correção necessária é lógica, envolvendo identidade de título, confirmação de entrega e recuperação. |
| JSON, chave Run, Discord e PS3 | Existem além do ciclo de vida do objeto .NET | Um lock dentro de uma instância é insuficiente para coordenar outros processos. Configuração e protocolo têm pontos de confirmação próprios. |

### Dependências críticas e propagação

```text
Windows → App.OnStartup → JSON pronto → criação da bandeja
                                   ├─ MainAsync → Registro Run → handshake Discord
                                   │              → GET / → GET de status → parser
                                   │              → busca de capa → SET_ACTIVITY → próximo ciclo
                                   └─ UpdateTrayTooltip → GET / + campos compartilhados
                                                        → Dispatcher.Invoke → TaskbarIcon
Saída → Cancel → Dispose da bandeja
```

O primeiro ponto de espera fica antes da interface. No segundo caminho, uma exceção antes do próximo ciclo interrompe a atualização de presença, enquanto a tarefa de tooltip pode continuar respondendo. O registro, a capa e o pipe entram em série no caminho crítico. Na versão corrigida, o polling publica uma observação imutável por ciclo, o dispatcher é o único proprietário da interface e o leitor do pipe pertence à sessão IPC. A interface e o worker convergem no mesmo encerramento aguardável. [Modelo de threading do WPF](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/threading-model)

## Fase 2 · Achados e regressões

A severidade considera o impacto no aplicativo. **Alto** indica interrupção prolongada do monitoramento, encerramento inseguro, consumo de memória potencialmente impeditivo ou perda de configuração. **Médio** indica degradação recuperável, consumo indevido ou estado incorreto. **Baixo** indica impacto limitado de apresentação, eficiência ou distribuição. As sequências descrevem interleavings e entradas do código original. Os nomes dos testes identificam verificações executadas na solução corrigida.

### APP-01 · [ALTO] Uma queda entre as duas sondagens encerra a presença

**Origem** — `App.xaml.cs` · App.MainAsync (63) e `Services/DiscordService.cs` · Update (63).

**Cenário na base**

1. O GET à raiz responde com sucesso.
2. O GET de status perde a conexão ou devolve corpo vazio.
3. GetGameInfoAsync devolve null e Update desreferencia game.Name. O worker não chega ao próximo ciclo.

**Causa raiz** — O operador ! apenas silencia o compilador. Uma resposta anterior positiva não garante dados no GET seguinte.

**Correção** — O único GET de status alimenta o ciclo. A ausência de uma amostra incrementa falhas, pula capa e publicação e permite recuperação no próximo ciclo.

**Regressões** — `MissingStatusDoesNotPublishNullOrEndMonitoring`, `BrokenReadsAndNonSuccessResponsesRecoverOnNextPoll`.

### APP-02 · [ALTO] Encerramento concorre com trabalhos pendentes

**Origem** — `App.xaml.cs` · App.OnStartup (24), MainAsync (63), UpdateTrayTooltip (156), OnExit (194), e `Helpers/IconHelper.cs` · GetTrayIcon (9).

**Cenário na base**

1. A bandeja inicia uma consulta ou o worker aguarda o Discord.
2. O usuário sai. OnExit cancela o token e descarta a bandeja imediatamente.
3. O I/O ainda pode completar e tentar despachar a atualização durante o shutdown. Pipe, clientes HTTP, CTS e HICON fornecido à bandeja carecem de descarte determinístico pela aplicação.

**Causa raiz** — As duas tasks são descartadas no startup. O cancelamento sozinho não aguarda o fim nem observa exceções. O wrapper da bandeja e o Icon recebido são recursos distintos.

**Correção** — MonitorSession retém a tarefa e observa o resultado. A UI para o timer, solicita cancelamento, aguarda a limpeza do worker e libera bandeja e HICON. O encerramento forçado do WPF pode aguardar o worker sem dependência circular do dispatcher.

**Regressões** — `ConcurrentStopsWaitForWorkerCleanupAndReturnTheSameCompletion`, `FatalWorkerErrorBecomesVisibleAndWaitsForCleanup`, `WpfSwitchesFromSetupToTrayAndClosesOnlyAfterWorkerAndIconCleanup`, `AbruptCancellationOfStatusReadSkipsAllOutputs`.

### APP-03 · [MÉDIO] A bandeja mistura estados de ciclos diferentes

**Origem** — `App.xaml.cs` · App.MainAsync (63) e UpdateTrayTooltip (156).

**Cenário na base**

1. O polling armazena os sensores do jogo A.
2. A bandeja confirma online usando uma segunda sondagem. Durante a montagem do texto, o polling substitui a referência por dados do jogo B ou por null.
3. O resultado pode conter valores de instantes diferentes, dados antigos ou uma desreferência nula entre a verificação e o uso.

**Causa raiz** — Sondagens independentes e várias leituras de _currentGame compõem uma única linha de status.

**Correção** — Um ciclo coleta o PS3 mesmo quando o Discord está fora. A interface recebe somente texto e modo de apresentação vindos de um snapshot publicado atomicamente.

**Regressões** — `TooltipAndPresenceUseOneSampleAndDoNotDuplicateUnits`, `Ps3StatusRemainsAvailableWhenDiscordIsOffline`.

### APP-04 · [BAIXO] Unidades duplicadas e separador sem leituras

**Origem** — `App.xaml.cs` · App.UpdateTrayTooltip (156), App.MainAsync (63), e `Services/HtmlParserService.cs` · ParseTemperatures (28).

**Cenário na base**

1. Habilite ShowTemperature.
2. O parser produz CPU 52°C e RSX 55°C, ou deixa os sensores ausentes.
3. A bandeja torna a acrescentar CPU/RSX e °C. No segundo caso o Discord pode receber apenas o separador.

**Causa raiz** — Tanto o parser quanto a apresentação formatam o mesmo dado.

**Correção** — O polling junta somente os sensores presentes e entrega a mesma representação à bandeja e ao Discord.

**Regressões** — `TooltipAndPresenceUseOneSampleAndDoNotDuplicateUnits`, `MissingStatusDoesNotPublishNullOrEndMonitoring`.

### APP-05 · [MÉDIO] Executar fora da bandeja deixa o app sem controle visível

**Origem** — `App.xaml.cs` · App.OnStartup (24), `App.xaml` e `MainWindow.xaml.cs` · MainWindow (7).

**Cenário na base**

1. Defina MinimizeToTray como false.
2. Inicie o programa.
3. O ramo que cria o menu é pulado e nenhuma janela é exibida. Falta uma ação de saída na interface.

**Causa raiz** — O programa só constrói interface no ramo que cria a bandeja.

**Correção** — Uma janela de status com Sair atende à configuração pendente, ao modo sem bandeja e a falhas fatais. A saída da janela percorre o mesmo ciclo de limpeza do menu.

**Regressões** — `WpfSwitchesFromSetupToTrayAndClosesOnlyAfterWorkerAndIconCleanup`, `FatalWorkerErrorBecomesVisibleAndWaitsForCleanup`.

### APP-06 · [BAIXO] Jogos com o mesmo nome herdam o cronômetro

**Origem** — `Services/DiscordService.cs` · GetCurrentTime (180) e `App.xaml.cs` · App.MainAsync (63).

**Cenário na base**

1. Inicie um título.
2. Troque por outro TitleId com o mesmo nome exibido.
3. A comparação pelo nome conserva o horário do título anterior.

**Causa raiz** — A chave de sessão ignora o identificador do jogo.

**Correção** — PresenceMonitor usa o TitleId quando disponível e preserva o início entre amostras do mesmo título.

**Regressões** — `TwoTitleIdsWithSameNameStartDistinctSessions`.

### APP-07 · [BAIXO] Atualizações idênticas e tentativas em cadência fixa

**Origem** — `App.xaml.cs` · App.MainAsync (63).

**Cenário na base**

1. Mantenha o PS3 no mesmo jogo e os sensores estáveis.
2. Cada ciclo reenvia o mesmo SET_ACTIVITY. Prolongue uma indisponibilidade e as tentativas continuam no mesmo intervalo.
3. O tráfego se repete sem mudança de estado ou redução de frequência.

**Causa raiz** — O laço não registra o último conteúdo confirmado nem distingue uma queda prolongada.

**Correção** — A sessão lembra a última atividade confirmada e a invalida após reconexão. Depois das cinco primeiras falhas o atraso aumenta até o maior valor entre 60 s e o intervalo configurado. A recuperação restabelece a cadência normal.

**Regressões** — `IdenticalActivityIsRetriedUntilAcknowledgedAndRepublishedOnReconnect`, `SustainedOutageBacksOffAndRecoveryRestoresConfiguredCadence`.

### CFG-01 · [ALTO] Primeira execução bloqueia a interface e esconde o erro

**Origem** — `Services/ConfigService.cs` · ReadJson (11), WaitIpChange (49), e `App.xaml.cs` · App.OnStartup (24).

**Cenário na base**

1. Inicie com o modelo de IP, um JSON editado pela metade ou um arquivo bloqueado.
2. WaitIpChange repete a leitura e chama Thread.Sleep no dispatcher.
3. O usuário não recebe o menu nem um motivo. Um erro permanente de leitura também pode ficar no catch genérico.

**Causa raiz** — O laço de espera síncrono antecede a UI e não aceita cancelamento.

**Correção** — A espera é assíncrona e cancelável. O usuário vê o caminho e o motivo. JSON em edição e compartilhamento negado podem se recuperar. Erros permanentes chegam ao supervisor.

**Regressões** — `MissingFileWaitsForUserAndCancelsPromptly`, `InvalidSnapshotIsReportedAndRepaired`, `LockedFileCanBeReadAsSoonAsEditorReleasesIt`, `PermanentReadFailureIsReportedToCaller`, `InvalidEncodingCanBeReplacedByExistingUtf16Config`.

### CFG-02 · [ALTO] Duas primeiras execuções podem sobrescrever a edição do usuário

**Origem** — `Services/ConfigService.cs` · ReadJson (11).

**Cenário na base**

1. Duas instâncias constatam que falta o JSON.
2. Uma publica o modelo e o usuário grava o endereço correto.
3. A outra prossegue com WriteAllText e trunca a edição ou encontra o arquivo ocupado.

**Causa raiz** — O teste de existência e a escrita com sobrescrita são operações separadas.

**Correção** — Cada instância conclui um temporário exclusivo no mesmo diretório. A renomeação sem sobrescrita publica um único vencedor. As restantes limpam seus temporários e leem o destino.

**Regressões** — `ConcurrentFirstRunPublishesACompleteTemplateOnceAndPreservesEdits`.

### CFG-03 · [ALTO] O objeto usado pode ser diferente do objeto validado

**Origem** — `Services/ConfigService.cs` · WaitIpChange (49) e ReadJson (11).

**Cenário na base**

1. A primeira leitura valida um IP.
2. O editor inicia outra gravação.
3. ReadJson reabre o arquivo e desserializa conteúdo diferente, que pode estar truncado ou conter IP inválido.

**Causa raiz** — A primeira desserialização é descartada antes da entrega ao consumidor.

**Correção** — Cada tentativa lê, desserializa e valida a mesma cópia. O objeto validado é o valor retornado.

**Regressões** — `ValidatedSnapshotIsReturnedWithoutASecondRead`.

### CFG-04 · [ALTO] O JSON mínimo documentado perde o ClientId padrão

**Origem** — `Services/ConfigService.cs` · ReadJson (11) e `Models/Config.cs` · inicialização de Config (3).

**Cenário na base**

1. Crie o JSON da seção Configuration do README com apenas Ip.
2. O desserializador inicializa os membros omitidos com zero e false.
3. O worker recebe ClientId zero e também perde a preferência padrão pela bandeja.

**Causa raiz** — Os padrões existiam somente no código que escrevia um arquivo novo.

**Correção** — Os padrões pertencem ao modelo e valem para arquivos antigos e novos. Um ID explicitamente inválido gera diagnóstico e pode ser reparado.

**Regressões** — `MinimalReadmeConfigKeepsClientAndTrayDefaults`, `InvalidSnapshotIsReportedAndRepaired`.

### CFG-05 · [MÉDIO] Intervalo muito alto interrompe Task.Delay

**Origem** — `Services/ConfigService.cs` · ReadJson (11) e `App.xaml.cs` · App.MainAsync (63).

**Cenário na base**

1. Use int.MaxValue para um intervalo em segundos.
2. O clamp original aplica apenas o mínimo.
3. O primeiro Task.Delay correspondente rejeita o valor e encerra a tarefa.

**Causa raiz** — O tipo int aceita um intervalo maior que o timer do .NET.

**Correção** — O leitor aplica os mínimos históricos e o máximo de 4.294.967 segundos aceito para um número inteiro de segundos.

**Regressões** — `AllIntervalsAreValidForTaskDelay`.

### CFG-06 · [MÉDIO] Arquivo de configuração desproporcional é materializado por inteiro

**Origem** — `Services/ConfigService.cs` · WaitIpChange (49) e ReadJson (11).

**Cenário na base**

1. Um editor salva outro documento extenso como PS3config.json.
2. A aplicação chama File.ReadAllText antes de validar o tipo de documento.
3. Se o documento continuar inválido, o laço repete a alocação.

**Causa raiz** — As leituras do arquivo local não tinham limite de tamanho.

**Correção** — O leitor verifica 64 KiB antes da alocação, mantém o arquivo aberto sem compartilhamento de escrita e confere o fim da leitura. Informa o excesso e permite substituir o arquivo.

**Regressões** — `OversizedConfigCanBeRepairedWithoutDeserializingIt`.

### REG-01 · [ALTO] Erro opcional no Registro impede todo o monitoramento

**Origem** — `Services/StartupService.cs` · TaskVerification (11) e `App.xaml.cs` · App.MainAsync (63).

**Cenário na base**

1. Execute com permissão de consulta e restrição de escrita na chave Run.
2. O código chama CreateSubKey mesmo quando a preferência já está correta.
3. Uma exceção sai antes da primeira iteração do polling.

**Causa raiz** — Uma operação de preferência do Windows está em série com a funcionalidade principal.

**Correção** — O adaptador abre a chave para consulta e só solicita escrita para uma alteração. A sessão mostra falhas esperadas do Registro e continua até a primeira leitura do PS3.

**Regressões** — `MatchingSettingNeedsNoWriteAccess`, `FailedRegistryWriteRemainsObservable`, `RegistryDeniedStillPollsAndShowsActionableWarning`.

### REG-02 · [MÉDIO] Inicialização no logon grava apenas o host dotnet

**Origem** — `Services/StartupService.cs` · TaskVerification (11).

**Cenário na base**

1. Execute a DLL por dotnet.exe e ative StartWithWindows.
2. O valor Run recebe apenas Environment.ProcessPath entre aspas.
3. O logon abre o host sem o caminho do aplicativo. Um caminho de processo ausente também pode produzir um comando vazio.

**Causa raiz** — O caminho do host e o caminho do aplicativo são valores diferentes nessa modalidade.

**Correção** — O comando do host inclui a DLL com caminho absoluto e aspas. O apphost e o executável single-file continuam registrados diretamente.

**Regressões** — `DotnetHostRegistersTheEntryAssemblyAndCanBeRemoved`, `MissingExecutableOrManagedEntryCannotOverwriteSetting`.

### IPC-01 · [ALTO] Conexão anunciada antes de o Discord aceitar a sessão

**Origem** — `Services/DiscordService.cs` · IsPipeConnected (15), ConnectPipe (23), Receive (159).

**Cenário na base**

1. O Windows aceita o pipe e a bandeja lê IsConnected.
2. O handshake envia client_id como número JSON. A resposta pode ser um erro ou um evento inesperado.
3. ConnectPipe imprime qualquer resposta recebida e retorna como se a sessão estivesse pronta.

**Causa raiz** — A conexão física era publicada cedo. O handshake não validava o tipo do identificador nem o evento READY.

**Correção** — A tentativa é privada até receber DISPATCH/READY. O ID segue como string decimal e tentativas rejeitadas liberam o stream antes da próxima porta.

**Regressões** — `OnlyReadyPublishesConnectionAndHandshakeUsesStringId`, `UnrecognizedHandshakeIsClosedAndNextPipeTried`.

### IPC-02 · [ALTO] Ponta silenciosa deixa o polling preso em leitura ou escrita

**Origem** — `Services/DiscordService.cs` · ConnectPipe (23), Send (127), Receive (159).

**Cenário na base**

1. A conexão do pipe termina dentro dos 200 ms.
2. A outra ponta atrasa uma parte da resposta ou deixa de consumir uma escrita.
3. ReadExactly, Write ou Flush permanece bloqueado e o token de saída não participa da espera.

**Causa raiz** — O timeout original só se aplica à conexão.

**Correção** — O transporte usa PipeOptions.Asynchronous, token e prazo para o handshake e os comandos. O leitor ocioso da sessão é cancelado e aguardado no descarte. A fila distingue cancelamento do proprietário e de quem aguarda sua vez.

**Regressões** — `SilentHandshakeTimesOutAndDisposesTransport`, `CancellationDuringPartialHandshakePropagates`, `BlockedAsyncWriteCanBeCanceled`, `WindowsPipeReadIsCanceledDuringAnIncompleteHandshake`, `CancelingQueuedCommandPreservesOwnersConnection`.

### IPC-03 · [ALTO] Escrita, rejeição e confirmação são confundidas

**Origem** — `Services/DiscordService.cs` · Send (127), Update (63), ClearActivity (108), e `App.xaml.cs` · App.MainAsync (63).

**Cenário na base**

1. Depois de READY, envie atividade ou a limpeza após cinco falhas de leitura.
2. O pipe cai na escrita ou o Discord devolve erro. O código original não lê respostas após o handshake nem atende PINGs.
3. A aplicação registra envio ou marca a limpeza como concluída mesmo sem confirmação. Uma sessão longa também acumula respostas não lidas.

**Causa raiz** — Send engolia erros e devolvia void. Não havia leitor para eventos da sessão nem correlação por nonce.

**Correção** — Um leitor processa eventos, responde a PING e resolve o comando com o nonce correspondente. As escritas são serializadas. A sessão só confirma entrega ou limpeza após a resposta esperada e uma falha permite nova tentativa.

**Regressões** — `RejectedClearReturnsFalseAndDisconnects`, `MissingAcknowledgementExpiresAndReleasesSession`, `BrokenWriteIsNotReportedAsDeliveredAndCanReconnect`, `IdleReaderAnswersPingBeforeNextCommand`, `FifthConsecutiveFailureClearsOnceAfterConfirmationAndRetriesFailure`, `ConcurrentCallersCompleteWithUniqueAcknowledgedCommands`.

### IPC-04 · [ALTO] Cabeçalho inválido controla a alocação de memória

**Origem** — `Services/DiscordService.cs` · Receive (159).

**Cenário na base**

1. Um stream de teste fornece um cabeçalho incoerente ou um quadro incompleto.
2. O leitor usa o comprimento recebido diretamente em new byte[length].
3. A tentativa pode desperdiçar memória, falhar na alocação ou ficar aguardando o restante do quadro.

**Causa raiz** — O código não verificava o comprimento nem o opcode antes de alocar.

**Correção** — O leitor rejeita comprimentos fora de 0 a 64 KiB, respeita a terminação da sessão e verifica a estrutura JSON. Os testes exercitam a borda com apenas um cabeçalho ou uma pequena resposta.

**Regressões** — `InvalidOrIncompleteFrameReleasesCandidate`, `UnrecognizedHandshakeIsClosedAndNextPipeTried`.

### IPC-05 · [MÉDIO] Unidade do cronômetro diverge do exemplo de SET_ACTIVITY

**Origem** — `Services/DiscordService.cs` · Update (63).

**Cenário na base**

1. Forneça um horário UTC conhecido.
2. O código converte o instante para milissegundos Unix.
3. Um consumidor que interpreta os segundos mostrados no exemplo de RPC recebe um valor mil vezes maior.

**Causa raiz** — O conversor usa milissegundos no campo timestamps.start do comando local.

**Correção** — A serialização usa segundos Unix. O teste inspeciona o valor numérico no pacote e confirma que uma resposta de outro nonce não conclui a operação.

**Regressões** — `UpdateWaitsForMatchingAcknowledgementAndSerializesTimestampInSeconds`.

### IPC-06 · [BAIXO] Nome longo do jogo ultrapassa o orçamento de texto

**Origem** — `Services/DiscordService.cs` · Update (63).

**Cenário na base**

1. O HTML contém um título longo ou muitos caracteres multibyte.
2. Update copia-o integralmente para os campos de atividade e large_text.
3. A mensagem pode ultrapassar o orçamento de texto do RPC clássico e ser rejeitada.

**Causa raiz** — O nome vindo do console era encaminhado sem normalização de comprimento.

**Correção** — O adaptador limita o texto a 128 bytes em UTF-8 e mantém os pontos de código inteiros. A política é compatível com largeImageText do SDK clássico.

**Regressões** — `LongUnicodeTitleFitsTheActivityTextWithoutSplittingAnEmoji`.

### NET-01 · [MÉDIO] Sondagens deixam respostas sem descarte e ignoram o fechamento

**Origem** — `Services/WebManService.cs` · IsPS3OnlineAsync (29), GetHtmlAsync (45), GetGameInfoAsync (59), e `Services/GameImageService.cs` · GetImageAsync (33).

**Cenário na base**

1. Uma sondagem HTTP termina e a resposta da raiz fica sem Dispose explícito.
2. Outra consulta inicia enquanto o usuário encerra a aplicação.
3. Os clientes e as operações continuam sem um caminho de encerramento coordenado. Uma resposta totalmente bufferizada já pode ter devolvido a conexão ao pool.

**Causa raiz** — Os serviços possuíam HttpClient, mas não implementavam descarte nem recebiam o token do chamador.

**Correção** — O worker possui os serviços. Cada operação recebe o token, as respostas são descartadas e os clientes fecham com a sessão. A medida comprova propriedade e liberação determinísticas, independentemente do comportamento do pool de sockets.

**Regressões** — `PollsStatusDirectlySupportsIPv6AndDisposesEveryResponse`, `WebManCancellationDoesNotBecomeOffline`, `CallerCancellationWinsAgainstConcurrentTransportFailure`, `CoverCancellationPropagatesAndDoesNotCacheFailure`.

### NET-02 · [MÉDIO] IPv6 validado na configuração produz URI incorreta

**Origem** — `Services/ConfigService.cs` · WaitIpChange (49) e `Services/WebManService.cs` · IsPS3OnlineAsync (29), GetHtmlAsync (45).

**Cenário na base**

1. Configure um IPv6 válido em formato literal.
2. O leitor aceita o IP e o serviço concatena diretamente http:// com seus dois-pontos.
3. A URI pode ser inválida e o catch converte o erro em console offline.

**Causa raiz** — Validação de endereço e construção da URI seguiam regras incompatíveis.

**Correção** — O serviço usa IPAddress e UriBuilder, preservando a sintaxe de host IPv6 nas duas rotas.

**Regressões** — `PollsStatusDirectlySupportsIPv6AndDisposesEveryResponse`.

### NET-03 · [MÉDIO] Conteúdo de status pode consumir memória ou virar texto incorreto

**Origem** — `Services/WebManService.cs` · GetHtmlAsync (45), GetGameInfoAsync (59) e `Services/HtmlParserService.cs` · Parse (10).

**Cenário na base**

1. O endpoint retorna uma página muito extensa ou bytes incompatíveis com o charset anunciado.
2. GetStringAsync materializa o corpo e o parser trata a string como uma página de status.
3. O processo consome memória ou apresenta conteúdo com caracteres de substituição.

**Causa raiz** — A fronteira HTTP não aplicava um teto específico para status nem validava a decodificação antes do parser.

**Correção** — O cliente limita o corpo a 512 KiB. A decodificação respeita charset e BOM, trata bytes inválidos e admite codificações legadas. O parser também limita comprimento e profundidade.

**Regressões** — `InvalidEncodingAndOverBudgetDocumentsAreUnavailable`, `DeclaredLegacyEncodingAndUnicodeBomPreserveTheTitle`, `BrokenReadsAndNonSuccessResponsesRecoverOnNextPoll`.

### HTML-01 · [MÉDIO] Páginas alheias e controles da página viram jogo ou XMB

**Origem** — `Services/HtmlParserService.cs` · Parse (10), ParseGame (50), ParseGameType (83).

**Cenário na base**

1. O servidor responde com uma página de manutenção ou com um link externo antes do título.
2. A presença ou ausência do primeiro target=_blank decide jogo ou XMB. O primeiro irmão com texto decide o nome.
3. O título, a capa ou o estado XMB podem ser falsos. Um separador ou botão pode virar o nome.

**Causa raiz** — O algoritmo confunde estrutura genérica de HTML com os marcadores do webMAN e não decodifica entidades.

**Correção** — O parser verifica a semântica dos links, prioriza o marcador explícito de XMB, trata multiMAN e jogos sem nome, descarta páginas desconhecidas e decodifica as entidades do título.

**Regressões** — `UnrecognizedPagesAreUnavailable`, `ParserDistinguishesTitleXmbAndManagerAndDecodesText`, `OlderTitleLinksNeedAWebManMarkerAndExplicitXmbWins`, `MissingGameNameDoesNotConsumeAStatusControl`.

### HTML-02 · [MÉDIO] Temperaturas desaparecem em múltiplas linhas ou recebem unidade errada

**Origem** — `Services/HtmlParserService.cs` · ParseTemperatures (28).

**Cenário na base**

1. O console envia os dois sensores em linhas distintas ou informa graus Fahrenheit.
2. A expressão regular original não atravessa toda quebra de linha e só captura números.
3. A saída fica vazia ou mostra um valor Fahrenheit com sufixo °C.

**Causa raiz** — A extração fixa a unidade e depende da disposição do HTML.

**Correção** — A leitura interpreta entidades HTML, atravessa quebras de linha e preserva a unidade de cada sensor.

**Regressões** — `TemperatureKeepsTheReportedUnits`, `ParserDistinguishesTitleXmbAndManagerAndDecodesText`.

### ART-01 · [ALTO] Uma busca de capa lenta paralisa a atualização do jogo

**Origem** — `Services/GameImageService.cs` · GetImageAsync (33) e `App.xaml.cs` · App.MainAsync (63).

**Cenário na base**

1. Entre num jogo e atrase a resposta de GameTDB.
2. O worker aguarda o GET. Respostas de ausência próximas ao limite podem fazer a busca passar por várias regiões em sequência.
3. O usuário muda de jogo ou encerra a aplicação, mas a operação original não recebe o cancelamento. O ciclo seguinte repete a pesquisa.

**Causa raiz** — O orçamento era por requisição, usando o padrão do HttpClient. Não havia prazo global, token nem reaproveitamento do último resultado.

**Correção** — A busca tem 3 s no total e respeita o token da aplicação. O cache guarda um título, com validade de 1 h para acerto e 1 min para fallback. Depois do prazo o ciclo prossegue com a chave local.

**Regressões** — `CoverSearchDeadlineAndTemporaryFailureCacheBoundWorkAndAllowRecovery`, `CoverCancellationPropagatesAndDoesNotCacheFailure`, `ConcurrentCoverLookupsKeepEachResultPairedWithItsOwnTitle`.

### ART-02 · [MÉDIO] Qualquer resposta HTTP bem-sucedida vira URL de capa

**Origem** — `Services/GameImageService.cs` · GetImageAsync (33).

**Cenário na base**

1. GameTDB devolve HTML de manutenção ou HTTP 204 para uma região.
2. IsSuccessStatusCode vale true.
3. O aplicativo retorna uma URL sem imagem e pode deixar de procurar outra região.

**Causa raiz** — A seleção da capa considerava apenas a classe do status HTTP. Um identificador irregular também entrava na URL.

**Correção** — O cliente valida o ID e descarta corpos declarados vazios, 204 e tipos declaradamente incompatíveis. Diferencia ausência regional de falha temporária. A validação é por metadados HTTP, sem baixar a imagem inteira.

**Regressões** — `MissingOrInvalidTitleMakesNoCoverRequest`, `CoverSkipsMissingOrHtmlResponsesCachesSuccessAndDisposesResources`, `CoverSkipsEmptySuccessAndRecoversFromBrokenTransport`.

### PKG-01 · [BAIXO] Distribuição inclui SQLite sem consumidor no processo

**Origem** — `PS3DiscordRichPresence.csproj` · ItemGroup/PackageReference (20), restauração do MSBuild.

**Cenário na base**

1. Restaure o projeto original com a auditoria NuGet habilitada.
2. Microsoft.Data.Sqlite traz SQLitePCLRaw.lib.e_sqlite3 2.1.11. A restauração sinalizou NU1903.
3. O pacote nativo participa da distribuição embora nenhuma classe do aplicativo use SQLite.

**Causa raiz** — Uma referência de pacote permaneceu na solução depois de perder sua utilidade para o código auditado.

**Correção** — A referência foi removida. O teste inspeciona o manifesto de dependências efetivamente compilado. A severidade local considera a ausência de chamada ao componente.

**Regressões** — `ApplicationManifestDoesNotShipUnusedSqliteLibraries`.

## Fase 3 · Código corrigido

Os 29 achados receberam correção e teste. Foram **12 altos, 12 médios e 5 baixos**. A causa raiz e a mudança correspondente a cada item estão no próprio achado. O índice leva aos arquivos de produção completos da entrega.

| Achados | Implementação |
|---|---|
| APP-01 a APP-07, REG-01 | [App.xaml.cs](PS3-Discord-Rich-Presence/App.xaml.cs), [MainWindow.xaml](PS3-Discord-Rich-Presence/MainWindow.xaml), [MainWindow.xaml.cs](PS3-Discord-Rich-Presence/MainWindow.xaml.cs), [Services/MonitorSession.cs](PS3-Discord-Rich-Presence/Services/MonitorSession.cs), [Services/PresenceMonitor.cs](PS3-Discord-Rich-Presence/Services/PresenceMonitor.cs) |
| CFG-01 a CFG-06 | [Services/ConfigService.cs](PS3-Discord-Rich-Presence/Services/ConfigService.cs), [Models/Config.cs](PS3-Discord-Rich-Presence/Models/Config.cs) |
| REG-01 e REG-02 | [Services/StartupService.cs](PS3-Discord-Rich-Presence/Services/StartupService.cs), [Services/MonitorSession.cs](PS3-Discord-Rich-Presence/Services/MonitorSession.cs) |
| IPC-01 a IPC-06 | [Services/DiscordService.cs](PS3-Discord-Rich-Presence/Services/DiscordService.cs), [Services/PresenceMonitor.cs](PS3-Discord-Rich-Presence/Services/PresenceMonitor.cs) |
| NET-01 a NET-03, HTML-01 e HTML-02 | [Services/WebManService.cs](PS3-Discord-Rich-Presence/Services/WebManService.cs), [Services/HtmlParserService.cs](PS3-Discord-Rich-Presence/Services/HtmlParserService.cs) |
| ART-01 e ART-02 | [Services/GameImageService.cs](PS3-Discord-Rich-Presence/Services/GameImageService.cs) |
| PKG-01 e testes no fluxo de release | [PS3DiscordRichPresence.csproj](PS3-Discord-Rich-Presence/PS3DiscordRichPresence.csproj), [PS3DiscordRichPresence.sln](PS3-Discord-Rich-Presence/PS3DiscordRichPresence.sln), [.github/workflows/release.yml](PS3-Discord-Rich-Presence/.github/workflows/release.yml) |

A atualização segue a ordem **amostra → envio → resposta do mesmo nonce → confirmação local**. Uma amostra ausente interrompe o envio daquela atividade. A quinta falha consecutiva habilita a limpeza. Se a limpeza falhar, o próximo ciclo tenta de novo. Uma falha na busca da capa permite usar a chave local. [RPC e SET_ACTIVITY](https://docs.discord.com/developers/topics/rpc) · [Campos de tempo da Rich Presence](https://docs.discord.com/developers/discord-social-sdk/development-guides/setting-rich-presence) · [Limites de texto do SDK RPC clássico](https://github.com/discord/discord-rpc/blob/master/include/discord_rpc.h)

O reconhecimento do título combina o link de metadados e os marcadores de jogo e XMB usados pelo webMAN. A propriedade do HICON foi conferida no código correspondente ao pacote Hardcodet 2.0.1. [Gerador de status webMAN](https://github.com/aldostools/webMAN-MOD/blob/master/include/cpursx.h) · [Descarte do TaskbarIcon](https://github.com/hardcodet/wpf-notifyicon/blob/0a9d1a92914db8fb6b1cca1f073469644cd9bf3b/src/NotifyIconWpf/TaskbarIcon.cs)

## Fase 4 · Suíte e validação

**Windows, SDK .NET 10.0.403, Release.** Cinco execuções consecutivas aprovaram os 92 casos cada uma, totalizando **460 execuções aprovadas, zero falhas e zero ignoradas**. A publicação do aplicativo autocontido em arquivo único para win-x64 também concluiu. A suíte usa xUnit 2.9.3, NSubstitute 5.3.0 e doubles locais para transporte, relógio e Registro.

| Arquivo de teste | Casos por execução | Cobertura |
|---|---:|---|
| [Tests/ConfigTests.cs](PS3-Discord-Rich-Presence/Tests/ConfigTests.cs) | 20 | JSON parcial, nulo, malformado, longo, BOM e codificação, acesso negado, arquivo em uso, cancelamento e disputa de 24 publicadores. |
| [Tests/StartupTests.cs](PS3-Discord-Rich-Presence/Tests/StartupTests.cs) | 7 | Preferência já atendida, ausência de caminho, host dotnet, remoção e erro de escrita em um Registro simulado. |
| [Tests/DiscordServiceTests.cs](PS3-Discord-Rich-Presence/Tests/DiscordServiceTests.cs) | 23 | Handshake, quadros parciais, escrita interrompida, respostas rejeitadas ou de outro nonce, PING, 64 chamadores simultâneos, cancelamento em fila e descarte. Inclui um par real de pipes do Windows com nome exclusivo. |
| [Tests/NetworkTests.cs](PS3-Discord-Rich-Presence/Tests/NetworkTests.cs) | 29 | Falhas HTTP, descarte, IPv6, charset, HTML, temperatura, prazo e cache de capas, 20 buscas concorrentes e cancelamento. |
| [Tests/PresenceMonitorTests.cs](PS3-Discord-Rich-Presence/Tests/PresenceMonitorTests.cs) | 7 | Recuperação de amostras, quinta falha, repetição de limpeza, títulos homônimos, estado coerente e reenvio após reconexão. |
| [Tests/MonitorSessionTests.cs](PS3-Discord-Rich-Presence/Tests/MonitorSessionTests.cs) | 5 | 32 pedidos concorrentes de saída, erro fatal visível, primeira sondagem após falha no Registro, backoff e manifesto de pacotes. |
| [Tests/DesktopLifetimeTests.cs](PS3-Discord-Rich-Presence/Tests/DesktopLifetimeTests.cs) | 1 | Janela WPF visível → bandeja → saída → conclusão do worker e descarte do HICON, usando um dispatcher STA real. |

### Executar a suíte

Em Windows com SDK .NET 10, abra o PowerShell na pasta da solução e execute os dois comandos. Os testes criam temporários próprios, usam um pipe com nome exclusivo e independem de credenciais, Discord e PS3.

```powershell
dotnet restore .\PS3DiscordRichPresence.sln
dotnet test .\PS3DiscordRichPresence.sln -c Release --no-restore
```

Para gerar o executável no formato do fluxo de release, execute a partir da mesma pasta.

```powershell
dotnet publish .\PS3DiscordRichPresence.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=false -p:IncludeNativeLibrariesForSelfExtract=true -o .\publish
```

### Verificação no ambiente do usuário

O GET de leitura em `/cpursx.ps3?/sman.ps3` respondeu **HTTP 200**. Numa consulta feita pelo **WebManService compilado**, o console estava no XMB. O parser devolveu `Name = "PlayStation 3"`, `IsOnXmb = true`, `TitleId = null`, CPU **40 °C** e RSX **36 °C**. O resolvedor retornou a chave `xmb`. Os casos de jogo em execução, multiMAN e capas regionais foram verificados com amostras controladas.

A tentativa de conexão ao Discord Desktop não obteve `READY` nesta sessão. A presença exibida no perfil permanece sem confirmação ao vivo. O envio e a limpeza foram exercitados com o transporte controlado da suíte. O teste físico limitou-se à consulta de status.

As barreiras, os sinais e os streams fragmentados impõem ordens de execução específicas. O teste WPF verifica o encerramento efetivo, e os testes de recursos verificam descarte e liberação por propriedades observáveis. A evidência cobre os interleavings descritos e a versão do console consultada.
