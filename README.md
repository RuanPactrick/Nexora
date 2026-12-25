# Nexora

Um só mouse e teclado para vários PCs com Windows. Leve o cursor até a borda da tela e ele passa para o PC ao lado.

> **Versão inicial.** Rede, arquivos e área de transferência têm testes automáticos. A troca de mouse e teclado entre dois PCs reais ainda não foi validada.

**[Baixar o Nexora.exe](https://github.com/RuanPactrick/Nexora/releases/latest/download/Nexora.exe)**

## Recursos

- Telas em qualquer posição: ao lado, acima ou abaixo, com um ou mais monitores por PC.
- Copiar e colar texto, imagens e arquivos entre os PCs (arquivos até 200 MB).
- Envio de arquivos e pastas arrastando para o PC na janela.
- Descoberta dos PCs na rede local e reconexão automática.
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

## Limitações

- Não funciona na tela de login nem nos avisos de permissão de administrador do Windows.
- Para controlar programas abertos como administrador, o Nexora também precisa rodar como administrador.
