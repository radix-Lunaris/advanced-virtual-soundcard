# Auralis 图标

原创三声道推子标记，使用石墨底色、青绿声道和浅色推子。三条不同高度的推子对应软件的多通道调音用途；外轮廓在浅色桌面和深色任务栏中都保留清晰边界。

- `auralis-mark.svg`：可编辑矢量设计源。
- `auralis-icon-source.png`：1024 × 1024、透明外边缘的渲染源。
- `auralis.ico`：32-bit RGBA 多尺寸 Windows 图标，包含 16、20、24、32、40、48、64、128、256 px。
- `auralis-icon-preview.png`：真实小尺寸图标在深浅背景下的预览。
- `auralis-{size}.png`：对应各 ICO 帧的 PNG，便于界面和文档引用。

重建：`powershell -NoProfile -ExecutionPolicy Bypass -File scripts/New-AuralisIcon.ps1`。脚本用同一组矢量形状进行高分辨率渲染和缩放，不依赖外部图像服务。

制作记录：内置图像生成工具因所在组未开启图像生成返回 HTTP 403；未使用任何替代模型或外部 API。最终资产采用项目原生、可复现的矢量绘制。

最初尝试的图像生成提示词：为专业虚拟调音台设计原创 Windows 图标；石墨与青绿配色，简洁声道汇流标记，透明背景，适合 16 px、小尺寸轮廓清晰，无文字、水印、细碎声波或夸张 3D。最终矢量版本采用三条不同位置的音量推子来增强与现有控制台的联系。
