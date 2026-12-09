// See https://aka.ms/new-console-template for more information

using AppBoxClient;
using PixUI.Platform.Win;

Channel.Init(new WebSocketChannel(new Uri("ws://localhost:5137/ws")));
WinApplication.Run(static () => new AppBoxDesign.HomePage());