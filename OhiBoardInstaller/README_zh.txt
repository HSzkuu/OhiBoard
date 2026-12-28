OhiBoard v1.4.4 — 教室一体机无限白板 & 高拍展台
==================================================

【安装目录说明】（根目录与宿主目录零散落 DLL！）
  OhiBoard.exe      根目录快捷启动器（零 DLL 混放，秒开主程序）
  Uninstall.exe     卸载程序
  core\             OhiBoard 核心程序集与配置（OhiBoard.dll 等）
  libs\             第三方依赖库（ClassIsland 官方 IPC、JSON 等）
  runtime\          独立 .NET 10 运行时（按 host\、shared\ 规范分层）
  service\          展台抬臂自启服务（CustomOneKeyStart.exe + config.ini）
  docs\             使用说明

【用户数据目录】
  配置文件与点名名单：%LOCALAPPDATA%\OhiBoard\config\
    - settings.json   软件偏好设置
    - roster.txt      随机点名班级名单（每行一个姓名）
  运行日志：          %LOCALAPPDATA%\OhiBoard\logs\
  默认导出图片目录：  图片\OhiBoard\

【常用手势与操作】
  1. 切换展台 / 白板：屏幕右侧边缘向左滑（或点拉手），或底部边缘向上滑
  2. 无限画布漫游缩放：双指捏合拖动 / 鼠标滚轮缩放 / 鼠标右键或中键拖动画布
  3. 手掌橡皮擦：      大面积手掌或三指并拢直接贴屏即可局部擦除
  4. 橡皮二级菜单：    选中橡皮后再次点击“橡皮”，可调大小或向右滑动清屏
  5. 抬臂自启直达展台：展开高拍展台自动唤起 OhiBoard 并直接进入展台画面
  6. 常用快捷键：
     - Ctrl + Z / Ctrl + Y：撤销 / 重做
     - Ctrl + V：           直接粘贴剪贴板截图到无限白板
     - Ctrl + ,：           打开系统设置（ClassIsland 互联 / 触屏 / 全屏）
     - F11：                真全屏 / 窗口模式切换
     - Esc：                关闭弹窗 / 退出教具 / 返回白板
