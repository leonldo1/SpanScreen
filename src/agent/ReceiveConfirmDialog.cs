using System;
using System.Drawing;
using System.Windows.Forms;

namespace NewLanVnc
{
    /// <summary>文件接收确认框：30 秒无操作自动拒绝，避免发送端无限等待。</summary>
    internal sealed class ReceiveConfirmDialog : Form
    {
        readonly Timer timer;
        readonly Label countdown;
        int seconds = 25;

        public ReceiveConfirmDialog(string name, string sizeText, string dir)
        {
            Text = "接收文件";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = true;
            TopMost = true;
            ClientSize = new Size(440, 200);
            Font = new Font("Microsoft YaHei UI", 9F);

            Label title = new Label();
            title.Text = "对方要发送文件：";
            title.SetBounds(16, 14, 408, 20);
            Controls.Add(title);

            Label detail = new Label();
            detail.Text = name + "\r\n大小：" + sizeText + "\r\n保存到：" + dir;
            detail.SetBounds(16, 38, 408, 70);
            Controls.Add(detail);

            countdown = new Label();
            countdown.Text = "25 秒内未操作将自动拒绝。";
            countdown.ForeColor = Color.DimGray;
            countdown.SetBounds(16, 112, 408, 20);
            Controls.Add(countdown);

            Button yes = new Button();
            yes.Text = "接收";
            yes.DialogResult = DialogResult.Yes;
            yes.SetBounds(250, 150, 80, 28);
            Controls.Add(yes);

            Button no = new Button();
            no.Text = "拒绝";
            no.DialogResult = DialogResult.No;
            no.SetBounds(340, 150, 80, 28);
            Controls.Add(no);

            // 默认按钮给"拒绝"：连按回车不应该等于接收文件。接收必须显式点。
            AcceptButton = no;
            CancelButton = no;

            timer = new Timer();
            timer.Interval = 1000;
            timer.Tick += delegate
            {
                seconds--;
                if (seconds <= 0)
                {
                    timer.Stop();
                    DialogResult = DialogResult.No;
                    return;
                }
                countdown.Text = seconds + " 秒内未操作将自动拒绝。";
            };
            timer.Start();
            FormClosed += delegate { timer.Stop(); timer.Dispose(); };
        }
    }
}
