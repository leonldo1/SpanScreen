using System;
using System.Windows;

namespace NewLanVncViewer
{
    /// <summary>
    /// 带证书信任循环的连接入口：连接页与查看窗重连共用同一份逻辑，
    /// 避免"重连时证书变了"两处行为不一致。
    /// </summary>
    internal static class RfbConnector
    {
        public static RfbClient Connect(string host, int port, string password, Window owner,
            bool plain = false)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                RfbClient c = null;
                try
                {
                    c = new RfbClient(host, port, password);
                    c.Plain = plain;
                    // 无计数 1 帧流水线：帧头补发下一次请求，帧尾不再干等；
                    // DesktopSize/全量刷新时 ReadFramebufferUpdate 会跳过补发。
                    c.PipelineEnabled = true;
                    // “流畅”档启用动态画质：拖动 JPEG、停手回无损；高清档始终无损。
                    int q = ViewerSettings.JpegQualityLevelFor(host + ":" + port);
                    c.AutoQuality = q >= 0;
                    if (q >= 0) c.SetQualityLevel(q);
                    // 首次连接不再弹核对窗：RfbClient 会静默记录指纹（TOFU）。
                    // 证书变化仍会在握手中被 CertPinStore 判为 Mismatch，走下面的确认流程。
                    c.Connect();
                    return c;
                }
                catch (CertMismatchException ex)
                {
                    if (c != null) c.Dispose();
                    if (owner == null) throw;
                    bool trust = (bool)owner.Dispatcher.Invoke((Func<bool>)delegate
                    {
                        return CertTrustDialog.Ask(owner, ex);
                    });
                    if (!trust) throw;
                    CertPinStore.Trust(ex.Host, ex.Port, ex.NewFingerprint);
                }
            }
            throw new Exception("已信任新证书，但连接仍未成功，请重试。");
        }
    }
}
