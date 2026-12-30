OhiBoard v1.14.00-20261230 — 教室一体机无限白板 & 高拍展台
==================================================

【安装目录说明】（根目录与宿主目录零散落 DLL，所有数据集中在 data\！）
  OhiBoard.exe      根目录快捷启动器（零 DLL 混放，秒开主程序）
  OhiDesktop.exe    桌面快捷小组件（可选）
  Uninstall.exe     卸载程序
  core\             OhiBoard 核心程序集与配置（OhiBoard.dll 等）
  data\             统一用户数据目录（与 core\ 同级，不再分散写入 AppData！）
    ├─ config\      软件偏好设置（settings.json）、OhiDesktop 配置、点名名单（roster.txt）
    ├─ logs\        Debug 全量运行日志（含书写/展台/渲染毫秒耗时，在设置中一键开启）
    ├─ plugins\     用户通过设置导入的第三方插件
    └─ plugin-configs\  插件独立持久化数据
  libs\             第三方依赖库（ClassIsland 官方 IPC、JSON 等）
  plugins\          程序目录级第三方插件扩展
  runtime\          独立 .NET 10 运行时（按 host\、shared\ 规范分层）
  service\          展台抬臂自启服务（CustomOneKeyStart.exe + config.ini）
  docs\             使用说明

【核心设计原则与默认文档路径】
  ★ 第一优先级：书写流畅度（所有日志、展台、插件与动画均不得阻塞书写主线程）
  默认板书保存目录：  文档\OhiBoard\
  默认展台照片目录：  文档\OhiBoard\Photos\
  默认导出图片目录：  图片\OhiBoard\

【常用手势与操作】
  1. 切换展台 / 白板：点击屏幕右侧「展台/白板」按钮（滑动不误触），或底部边缘上滑
  2. 无限画布漫游缩放：双指平行拖动优先漫游，明显捏合张开触发缩放 / 鼠标滚轮缩放
  3. 展台自由旋转与笔迹随动：点击展台「旋转」可 0°~360° 任意角度调节，或双指扭转；展台批注笔迹与画面 100% 同步旋转缩放移动
  4. 原生 .ohib 板书格式：支持 Ctrl+S 保存、Ctrl+O 打开、拖拽导入及双击 .ohib 直接打开（完整保留多页矢量笔触与贴图）
  5. 手掌橡皮擦：      大面积手掌或三指并拢直接贴屏即可局部擦除
  6. 常用快捷键：
     - Ctrl + S / Ctrl + Shift + S：保存 / 另存为 .ohib 板书工程
     - Ctrl + O：           打开 .ohib 板书工程
     - Ctrl + Z / Ctrl + Y：撤销 / 重做
     - Ctrl + V：           直接粘贴剪贴板截图到无限白板
     - Ctrl + ,：           打开系统设置（ClassIsland 互联 / 触屏 / 全屏）
     - F11：                真全屏 / 窗口模式切换
     - Esc：                关闭弹窗 / 退出教具 / 返回白板
