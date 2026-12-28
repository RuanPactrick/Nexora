# Nexora

Um só mouse e teclado para vários PCs com Windows. Leve o cursor até a borda da tela e ele passa para o PC ao lado.

> **Versão inicial.** Rede, arquivos e área de transferência têm testes automáticos. A troca entre dois PCs reais já funcionou, mas foi pouco testada.

**[Baixar o Nexora.exe](https://github.com/RuanPactrick/Nexora/releases/latest/download/Nexora.exe)**

### O antivírus bloqueou o download?

O Nexora ainda não tem assinatura digital, e o Defender pode desconfiar de programas novos que usam o mouse e o teclado. Dá para montar o programa no seu próprio PC, a partir deste código, sem baixar um `.exe` e sem desligar o antivírus:

1. **[Baixe o código em ZIP](https://github.com/RuanPactrick/Nexora/archive/refs/heads/main.zip)**.
2. Clique nele com o botão direito e escolha **Extrair tudo**.
3. Na pasta extraída, abra o **Instalar.cmd**.

Ele usa o compilador que já vem no Windows, não pede administrador e instala só para o seu usuário. Se o antivírus bloquear também o resultado, a instalação para e avisa.

## Recursos

- Telas em qualquer posição: ao lado, acima ou abaixo, com um ou mais monitores por PC.
- Copiar e colar texto, imagens e arquivos entre os PCs (arquivos até 200 MB).
- Envio de arquivos e pastas arrastando para o PC na janela.
- Descoberta dos PCs na rede local e reconexão automática, mesmo quando um deles troca de Wi-Fi ou de IP.
- Conexão criptografada, com pareamento por código.
- Aviso de novas versões e atualização por um botão, dentro do próprio programa.
- Visual roxo com tema escuro ou claro.
- Proteção contra trocas sem querer: cantos ignorados, resistência na borda e bloqueio em tela cheia.

## Como usar

1. Abra o `Nexora.exe` nos dois PCs e permita o acesso em redes privadas se o Firewall do Windows perguntar.
2. Em um deles, digite o código que aparece no outro e clique em **Conectar**.
3. Arraste as telas para a posição real na mesa.

### PCs em Wi-Fi ou roteadores diferentes

A busca automática cobre a própria rede e a do roteador acima dela. Se não encontrar:

1. Vá ao PC que está no **segundo** roteador.
2. Digite nele o código e o IP do PC que está no roteador **principal**.

O caminho contrário costuma ser bloqueado pelo segundo roteador. Redes de convidados e internets separadas não se enxergam; nesse caso, ponha os dois PCs na mesma rede.

### Quando um PC troca de rede

O Nexora percebe a troca e procura os outros PCs sozinho: primeiro nos endereços que já conhece, depois na rede local. Se os PCs tiverem o [Tailscale](https://tailscale.com), ele também serve de caminho quando não há ligação direta, por exemplo fora de casa. Ao voltar, o Nexora retorna à rede local, que é mais rápida, assim que o mouse não estiver em uso no outro PC.

Sem Tailscale ou outra VPN, PCs em internets diferentes não se conectam.

Feche programas parecidos, como o Mouse without Borders, antes de usar.

| Atalho | Ação |
| --- | --- |
| Ctrl+Alt+F1 a F8 | Ir para o PC desse número |
| Ctrl+Alt+Home | Voltar para este PC |
| Ctrl+Alt+F12 | Prender ou soltar o cursor |

## Compilar

Não precisa instalar nada: o script usa o compilador C# que já vem no Windows (.NET Framework 4.8).

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

Acrescente `-Testes` para rodar também os testes.

## Rede e segurança

- Usa a porta TCP 15200 para a conexão e a UDP 15201 para a descoberta.
- Cada conexão usa ECDH P-256 efêmero combinado com o código do grupo, AES-256-CBC e HMAC-SHA256. O protocolo é próprio e não passou por auditoria externa.
- Quem tem o código controla os PCs do grupo. Trate-o como uma senha.
- Para procurar atualizações, consulta o GitHub ao abrir e a cada 6 horas. Dá para desligar em Opções.
- O nome do PC é anunciado na rede local para a descoberta.
- Os PCs do grupo guardam os IPs uns dos outros para se reencontrarem.
- Quando um PC do grupo some, procura a porta 15200 nos endereços das redes domésticas (192.168.x e 10.0.0 a 10.0.1): logo depois, de novo após 30 segundos e então a cada 5 minutos.

## Limitações

- Não funciona na tela de login nem nos avisos de permissão de administrador do Windows.
- Para controlar programas abertos como administrador, o Nexora também precisa rodar como administrador.
