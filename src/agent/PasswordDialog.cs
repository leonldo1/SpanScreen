using System;
using System.Drawing;
using System.Security.Cryptography;
using System.Windows.Forms;

namespace NewLanVnc
{
    internal sealed class PasswordDialog : Form
    {
        const string RandomChars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        readonly TextBox box;
        readonly bool allowEmpty;

        public string Password { get; private set; }

        public PasswordDialog(string current)
            : this(current, null, null, false)
        {
        }

        /// <summary>allowEmpty=true 时留空表示"清除"（用于仅查看密码）。</summary>
        public PasswordDialog(string current, string title, string label, bool allowEmpty)
        {
            this.allowEmpty = allowEmpty;
            Text = string.IsNullOrEmpty(title) ? "修改密码" : title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(320, 110);
            Font = new Font("Microsoft YaHei UI", 9F);

            Label lab = new Label();
            lab.Text = string.IsNullOrEmpty(label)
                ? "新密码（8 位字母与数字组合，不能纯数字）："
                : label;
            lab.AutoSize = true;
            lab.Location = new Point(12, 12);
            Controls.Add(lab);

            box = new TextBox();
            box.Location = new Point(12, 36);
            box.Width = 200;
            box.MaxLength = 8;
            box.UseSystemPasswordChar = true;
            box.Text = current ?? "";
            Controls.Add(box);

            Button random = new Button();
            random.Text = "随机生成";
            random.Location = new Point(220, 36);
            random.Width = 80;
            random.Click += delegate { box.Text = RandomPassword(); };
            Controls.Add(random);

            Button ok = new Button();
            ok.Text = "确定";
            ok.Location = new Point(120, 70);
            ok.Width = 80;
            ok.Click += delegate { TryOk(); };
            Controls.Add(ok);

            Button cancel = new Button();
            cancel.Text = "取消";
            cancel.Location = new Point(210, 70);
            cancel.Width = 80;
            cancel.DialogResult = DialogResult.Cancel;
            Controls.Add(cancel);

            AcceptButton = ok;
            CancelButton = cancel;
        }

        void TryOk()
        {
            string pw = box.Text;
            if (allowEmpty && pw.Length == 0)
            {
                Password = "";
                DialogResult = DialogResult.OK;
                Close();
                return;
            }
            bool valid = pw.Length == PasswordPolicy.Length;
            if (valid)
                foreach (char c in pw)
                    if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))) valid = false;
            if (!valid || PasswordPolicy.IsWeak(pw))
            {
                MessageBox.Show(this, "请输入 8 位字母与数字组合（不能纯数字或全同字符）。", "密码无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Password = pw;
            DialogResult = DialogResult.OK;
            Close();
        }

        static string RandomPassword()
        {
            byte[] b = new byte[8];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            char[] c = new char[8];
            for (int i = 0; i < c.Length; i++) c[i] = RandomChars[b[i] % RandomChars.Length];
            return new string(c);
        }
    }
}