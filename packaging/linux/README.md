# HD2Mimnt Linux 桌面打包

发布包（`HD2Mimnt-<版本>-linux-x64[-self-contained].tar.gz`）解压后的根目录会附带本目录内容：

- `install.sh` / `uninstall.sh`：注册/移除当前用户的应用菜单入口与 `nxm://` 协议处理器，无需 root。
- `hd2mimnt.desktop.in`：桌面入口模板；`install.sh` 把 `@APP_EXEC@` 替换为解压目录中 `HD2Mimnt.UI` 的绝对路径。
- `icons/`：与 Windows 应用图标（`src/HD2Mimnt.UI/Assets/app.ico`）同源的 SVG 与 16/32/48/128/256 多尺寸 PNG。

## 安装

```bash
tar -xzf HD2Mimnt-<版本>-linux-x64-self-contained.tar.gz
cd HD2Mimnt-<版本>-linux-x64-self-contained
./install.sh
```

请解压到仅当前用户可写的目录（例如 `~/HD2Mimnt`）。桌面入口的 `Exec` 指向解压目录里的程序，`install.sh` 会从程序向上检查到 `/`：属主必须是当前用户或 root、其他用户不可写、同组可写仅当属组是当前用户主组；`/tmp` 或共享目录会被拒绝，避免程序被他人替换后在打开 `nxm://` 链接时执行。

安装后应用出现在桌面应用菜单，`xdg-open nxm://...` 会交由 HD2Mimnt 打开（`xdg-mime default hd2mimnt.desktop x-scheme-handler/nxm`）。
移动或删除解压目录后重新运行 `./install.sh` 或 `./uninstall.sh`。

## 说明

- `install.sh` 不复制程序文件，桌面入口指向当前解压目录；目录移动后需重新运行 `install.sh`。
- `install.sh` 拒绝包含控制字符（含换行）的安装路径；`Exec` 中的字面 `%` 按桌面入口规范转义为 `%%`。
- 两脚本仅在 `XDG_DATA_HOME`/`XDG_CONFIG_HOME` 为绝对路径时采用，否则回退默认目录（XDG 规范要求绝对路径）。
- `uninstall.sh` 移除桌面入口与图标，并清理 `mimeapps.list` 中值为 `hd2mimnt.desktop` 的 `nxm://` 默认关联（不删除程序文件，也不影响指向其它处理器的关联；`mimeapps.list` 是软链时保留软链本身，只改目标内容）。
- 若系统中已有第三方 `nxm://` 处理器，`install.sh` 与程序运行期注册都只登记本应用，不主动改写现有默认关联；需要接管时在桌面环境的默认应用设置中选择 HD2Mimnt。
