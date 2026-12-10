using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace jkcnsl
{
    static class StreamHelpers
    {
        /// <summary>
        /// WebSocketの終了ハンドシェイクを行う。終了フレームを送ったあと、サーバの終了フレームをcloseWaitまで待つ。
        /// CloseAsync()と違って受信中のタスクがあっても使え、サーバが応答しなくてもcloseWaitで打ち切る。
        /// </summary>
        /// <param name="pendingReceive">受信中のタスク。なければnull</param>
        /// <returns>打ち切ったときにまだ受信中のタスク(呼び出し側で回収する)。なければnull</returns>
        public static async Task<Task<WebSocketReceiveResult>> CloseGracefullyAsync(
            WebSocket ws, Task<WebSocketReceiveResult> pendingReceive, TimeSpan sendTimeout, TimeSpan closeWait, CancellationToken ct)
        {
            if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
            {
                using (var sendCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    sendCts.CancelAfter(sendTimeout);
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", sendCts.Token);
                }
            }

            // サーバの終了フレームを待つ(受信したデータは捨てる)
            Task deadline = Task.Delay(closeWait);
            var buffer = new byte[256];
            while (ws.State == WebSocketState.CloseSent && !ct.IsCancellationRequested)
            {
                pendingReceive = pendingReceive ?? ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                if (await Task.WhenAny(pendingReceive, deadline) != pendingReceive)
                {
                    // 打ち切り
                    break;
                }
                try
                {
                    WebSocketReceiveResult result = await pendingReceive;
                    pendingReceive = null;
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }
                }
                catch
                {
                    pendingReceive = null;
                    break;
                }
            }
            return pendingReceive;
        }
    }
}
