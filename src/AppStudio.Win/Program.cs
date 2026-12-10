// See https://aka.ms/new-console-template for more information

using AppBoxClient;
using PixUI.Platform.Win;

PixUI.Render.Init(new PixUI.Drawing.Skia.SkiaRender());
Channel.Init(new WebSocketChannel(new Uri("ws://localhost:5000/ws")));
WinApplication.Run(static () => new AppBoxDesign.HomePage());