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
                    string hostKey = (host != null && host.IndexOf(':') >= 0 && !host.StartsWith("[", StringComparison.Ordinal))
                        ? ("[" + host + "]:" + port)
                        : (host + ":" + port);
                    int q = ViewerSettings.JpegQualityLevelFor(hostKey);
                    c.AutoQuality = q >= 0;
                    if (q >= 0) c.SetQualityLevel(q);
                    // P1-01: 首次连接防 MITM：
                    // 1) 若通过粘贴含指纹的邀请信息连接，离线比对一致则 0 弹窗通过，不一致立即按 MITM 警报拦截；
                    // 2) 若手输 IP 首次连接陌生主机，弹 CertTrustDialog.AskFirstUse 核对指纹后再发送密码。
                    c.FirstUseConfirm = delegate(string addr, string fp)
                    {
                        bool hadExpected;
                        string expectedFp;
                        if (CertPinStore.CheckExpectedFingerprint(host, port, fp, out hadExpected, out expectedFp))
                            return true;
                        if (hadExpected)
                            throw new CertMismatchException(host, port, expectedFp, fp);
                        if (owner == null) return false;
                        return (bool)owner.Dispatcher.Invoke((Func<bool>)delegate
                        {
                            return CertTrustDialog.AskFirstUse(owner, addr, fp);
                        });
                    };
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
