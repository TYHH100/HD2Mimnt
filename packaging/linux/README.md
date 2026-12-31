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

安装后应用出现在桌面应用菜单，`xdg-open nxm://...` 会交由 HD2Mimnt 打开（`xdg-mime default hd2mimnt.desktop x-scheme-handler/nxm`）。
移动或删除解压目录后重新运行 `./install.sh` 或 `./uninstall.sh`。

## 说明

- `install.sh` 不复制程序文件，桌面入口指向当前解压目录；目录移动后需重新运行 `install.sh`。
- `uninstall.sh` 移除桌面入口与图标，并清理 `mimeapps.list` 中值为 `hd2mimnt.desktop` 的 `nxm://` 默认关联（不删除程序文件，也不影响指向其它处理器的关联）。
- 若系统中已有第三方 `nxm://` 处理器，`install.sh` 与程序运行期注册都只登记本应用，不主动改写现有默认关联；需要接管时在桌面环境的默认应用设置中选择 HD2Mimnt。
