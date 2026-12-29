# LenoDrive

Cliente **não oficial** do OneDrive para Ubuntu e outras distribuições Linux. Entra com a sua conta Microsoft pessoal e mantém pastas do OneDrive sincronizadas com uma pasta do computador, nos dois sentidos.

Feito com [Avalonia](https://avaloniaui.net/) 12 e .NET 11, compilado com Native AOT (inicia rápido e usa pouca memória).

> **Projeto não oficial.** O LenoDrive não é afiliado, patrocinado nem endossado pela Microsoft. OneDrive e Microsoft são marcas registradas da Microsoft Corporation.

> **Beta.** A sincronização ainda está em fase inicial. Mantenha um backup dos arquivos importantes.

## Recursos

- **Login com a conta Microsoft** pelo navegador. O app nunca vê a sua senha.
- **Sincronização bidirecional:** o que muda no computador sobe, o que muda na nuvem desce.
- **Escolha o que sincronizar:** a pasta local e quais pastas da nuvem entram. Arquivos soltos na raiz também sincronizam.
- **Mover e renomear sem reenviar:** o arquivo é movido do outro lado, sem transferir o conteúdo.
- **Conflitos sem perda:** se o mesmo arquivo mudar nos dois lados, as duas versões ficam (a local é renomeada para `nome (conflito).ext`).
- **Exclusões seguras:** o que é apagado vai para a lixeira (do sistema ou do OneDrive), nunca é apagado de vez. Muitas exclusões de uma vez pedem confirmação.
- **Ignorar arquivos e pastas** por nome, curinga (`*.log`) ou caminho. Já vem com as pastas de dependências e build mais comuns e o histórico do git (`.git`, `node_modules`, `dist`, `bin`, `obj`, `target`, `vendor`, `.venv`, `__pycache__`…).
- **Ignorar uma pasta inteira** criando nela um arquivo vazio `.leno-drive-ignore`. Só o marcador sincroniza, então basta criar em um computador. Apagar o marcador volta a sincronizar a pasta. Vale para pastas dentro das marcadas na árvore (não para a pasta raiz).
- **Andamento detalhado:** fase atual, progresso geral e do arquivo, velocidade, tempo restante, contadores e histórico com filtro de problemas.
- **Selos no Nautilus:** verde para o que está sincronizado, azul para o que está sincronizando, laranja (relógio) para o que está aguardando, cinza para o que não sincroniza (requer `python3-nautilus`; depois de instalar, rode `nautilus -q`).
- **Sincronização incremental:** depois da primeira vez, só pede à nuvem o que mudou.
- **Inicia com o sistema** (opcional), direto na bandeja, e **notifica** erros, conflitos e exclusões pendentes.
- **Limpar da nuvem** o que já foi enviado e hoje está na lista de ignorados.
- **Pausar e retomar** pela janela ou pela bandeja; a pausa continua valendo depois de reiniciar o app.
- **Atualização com um clique:** quando há release nova, o botão baixa o `.deb`, confere o SHA-256, instala (pede a sua senha) e reabre o app. A janela mostra a versão atual e permite buscar atualizações.
- **Fica na bandeja,** com status no ícone (sincronizando, erro) e sincronização automática a cada 5 minutos ou quando algo muda na pasta.

## Requisitos

- Linux x64 com ambiente gráfico (testado no Zorin OS 18, baseado no Ubuntu 24.04).
- Conta Microsoft **pessoal** (Outlook, Hotmail, Live). Contas corporativas e escolares não são suportadas.
- Para mostrar o ícone na bandeja no GNOME: extensão *AppIndicator* (já ativa no Zorin e no Ubuntu).

## Instalação

Baixe o `.deb` da [última release](../../releases/latest) e instale:

```bash
sudo apt install ./lenodrive_*_amd64.deb
```

O LenoDrive aparece no menu de aplicativos. Para remover: `sudo apt remove lenodrive`.

## Windows

Baixe o `LenoDrive_*_win-x64-setup.exe` da [última release](../../releases/latest) e execute. Instala só para o seu usuário, sem pedir administrador, e se atualiza pelo botão do app. A pasta padrão é `LenoDrive` no seu perfil: **não use a pasta do OneDrive oficial**.

O instalador não é assinado, então o SmartScreen pode pedir **Mais informações → Executar assim mesmo**. Os selos de arquivo são só do Linux.

## Compilar

Requer o [.NET 11 SDK](https://dotnet.microsoft.com/download), além de `clang` e `zlib1g-dev` para o Native AOT.

Gerar o pacote `.deb` (sai em `dist/`):

```bash
sudo apt install clang zlib1g-dev
packaging/build-deb.sh
sudo apt install ./dist/lenodrive_*_amd64.deb
```

Só compilar e rodar, sem instalar:

```bash
dotnet publish -c Release -o publish
./publish/lenodrive
```

O executável precisa das bibliotecas `libSkiaSharp.so` e `libHarfBuzzSharp.so` ao lado dele. Para desenvolver (sem AOT): `dotnet run`.

## Releases

O workflow [`build.yml`](.github/workflows/build.yml) gera o `.deb` a cada push e pull request. Num push na `main` em que o `<Version>` do [`LenoDrive.csproj`](LenoDrive.csproj) mudou, ele cria a tag `v<versão>` e publica a release com o `.deb` e o `SHA256SUMS`. Push sem mudar a versão não publica nada.

Para lançar uma versão: aumente o `<Version>` no csproj e faça o push (ou o merge) na `main`.

## Primeiro uso

1. Clique em **Entrar com a Microsoft** e faça o login no navegador que abrir.
2. Escolha a **pasta local** (padrão: `~/OneDrive`).
3. Marque as **pastas da nuvem** que quer sincronizar.

A sincronização começa sozinha. Fechar a janela deixa o app rodando na bandeja; para encerrar, use **Sair** no menu do ícone.

## Como a sincronização decide

A cada rodada, o LenoDrive compara três coisas: como está o computador, como está a nuvem e como estava tudo no fim da última sincronização.

| Situação | O que acontece |
|---|---|
| Mudou só no computador | Envia para a nuvem |
| Mudou só na nuvem | Baixa para o computador |
| Mudou nos dois lados, com conteúdo igual | Nada |
| Mudou nos dois lados, com conteúdo diferente | Mantém as duas versões (`nome (conflito).ext`) |
| Apagado de um lado, modificado do outro | A modificação vence e o arquivo volta |
| Apagado de um lado, sem mudanças do outro | Apaga do outro lado (vai para a lixeira) |

Se mais de 100 itens forem ser apagados de uma vez, nada é apagado até você escolher **Confirmar exclusões** ou **Restaurar**.

## Arquivos do app

| Arquivo | Conteúdo |
|---|---|
| `~/.config/lenodrive/settings.json` | Pasta local, pastas selecionadas, itens ignorados, sincronização automática |
| Chaveiro do sistema | Token de acesso (sem chaveiro, `~/.config/lenodrive/token.json` com permissão 600) |
| `~/.local/state/lenodrive/remote-index.json` | Cópia da lista de arquivos da nuvem |
| `~/.local/state/lenodrive/sync-state.json` | Estado da última sincronização |

Para começar do zero, saia do app e apague essas pastas. Seus arquivos não são afetados.

## Usar o seu próprio registro de app (opcional)

O LenoDrive já vem com um *Client ID* registrado no Microsoft Entra. Ele não é segredo: só identifica o app para a Microsoft, e cada pessoa entra com a própria conta.

Se preferir usar o seu:

1. Em [portal.azure.com](https://portal.azure.com), abra **Registros de aplicativo** → **Novo registro**.
2. Em *Tipos de conta*, escolha **Somente contas pessoais**.
3. Em *URI de redirecionamento*, escolha **Cliente público/nativo** e digite `http://localhost`.
4. Copie o **ID do aplicativo (cliente)** e coloque em `ClientId` no `~/.config/lenodrive/settings.json`.

## Limitações conhecidas

- Nomes que diferem só em maiúsculas/minúsculas (permitidos no Linux, não no OneDrive) não são tratados.
- Os selos aparecem só no Nautilus. A pasta fica verde mesmo que algum arquivo dentro dela ainda esteja pendente.

## Licença

[MIT](LICENSE)
