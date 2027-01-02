# 脚本函数手册

> 面向脚本编写者的函数使用说明：覆盖脚本可直接调用的全部内置函数与 stdlib 函数。
> 每个函数给出签名、参数说明、返回值与示例。

## 阅读约定

- 类型标注：`INT` 整数、`DOUBLE` 小数、`BOOL` 布尔、`STRING` 字符串、`BYTE[]` 字节数组
- `[参数]` 表示可选参数，省略时使用默认值
- 两种调用写法都合法：
  - 独立语句不带括号：`WAIT 100`、`BEEP 440, 100`
  - 只有表达式中的调用带括号：`$x = LEN($arr)`、`WAIT RAND(100) + 50`
- 平台标注：【桌面】= GUI / CLI 运行；【单片机】= 编译 `.ecx` 烧录后运行

---

## 1. 输出与提醒

### PRINT [message]
向运行日志输出一行。

| 参数 | 类型 | 说明 |
|------|------|------|
| message | STRING | 要输出的内容，可省略（省略时输出空行） |

```ecs
PRINT "开始执行"
$x = 5
PRINT $x                 # 输出 5
PRINT "计数: " & $x      # 用 & 拼接，输出 计数: 5
```

- `PRINT` 和 `ALERT` 用 `&` 分隔文本段。裸文本不需要引号，完整的变量和常量段替换为其值。带引号的文本可以包含 `&`。
- `PRINT RAND()` 输出原文 `RAND()`。函数调用、运算和数组索引的结果需先存入变量再输出。
- 文本以 `\` 结尾表示续行：下一段输出接在同一行。

### ALERT message
向运行日志写入提醒，并通过桌面宿主配置的通知渠道推送。单片机上静默忽略。

| 参数 | 类型 | 说明 |
|------|------|------|
| message | STRING | 提醒内容；行尾 `\` 续行规则与 PRINT 相同 |

```ecs
ALERT "任务完成"
```

在「用户配置 → 推送设置」展开列表中的「qq bot」，填写 QQ 开放平台机器人的 AppID、AppSecret，验证凭据后绑定私聊或群聊接收方，并发送图文测试。使用该项右侧的开关启用通知，最后点击窗口底部的「保存」。QQ 与 PushPlus、Bark、自定义 Webhook 使用同一份推送列表、统一保存和发送入口；「添加配置」也可添加 QQ 推送项。验证、绑定和测试期间的设置只保留在当前编辑项中，点击「取消」不会应用这些修改。绑定码每 60 秒更新，只接受当前六位数字；群聊绑定需 @机器人。机器人须具有对应的私聊／群聊消息权限，开发阶段接收方须在 QQ 开放平台允许的测试范围内。

qq bot 编辑区顶部的「使用教程」可打开三阶段图文教程，包含 12 步注册截图、接入说明和 `ALERT` 示例；截图支持放大，返回配置保留当前输入。旁边的 [QQ 开放平台](https://q.qq.com/#/apps) 超链接会在默认浏览器中打开机器人管理页面。也可阅读 [qq bot 使用教程](QQ_BOT_SETUP.md)。

QQ 默认发送提醒文字和触发 `ALERT` 时的最新视频帧，图片会压缩为 JPEG；没有视频帧时使用 EasyCon Logo。发送在后台排队，失败会写入日志，不中断脚本。最多等待 20 条通知，满队列时当前通知会被拒绝并记录原因。关闭自动通知或更改凭据会取消旧队列，已提交的消息仍可能送达。

AppSecret 默认只在当前应用会话内保留；Windows 可勾选「记住 AppSecret」使用当前 Windows 用户的 DPAPI 加密保存。重启后未保存密钥时，需重新填写并启用通知。图文测试始终包含图片。

推送配置统一保存在 `%APPDATA%\easycon\alert.json`，QQ 接入参数属于该文件中的一个推送项。旧版独立 QQ 配置会在首次使用新版本时迁入列表；原有推送配置与已加密保存的凭据会保留。

如果列表提示还有配置未显示，点击「显示全部」即可管理迁入的 QQ 项。首次迁移无法写入文件时，软件会继续使用内存配置并提示重新保存，原文件会保留。

CLI `run` 使用相同用户配置，也支持 `ALERT` 图文通知，并在脚本结束后等待队列发送完成（最多 60 秒）。单片机独立运行时没有桌面网络与视频源，因此无法发送 QQ 通知。

### BEEP(freq, duration)
蜂鸣。仅 Windows 桌面发声；其他平台静默。

| 参数 | 类型 | 说明 |
|------|------|------|
| freq | INT | 频率，37~32767 Hz（超出范围运行时报错） |
| duration | INT | 时长，毫秒 |

```ecs
BEEP 1000, 200
```

---

## 2. 延时与时间

### WAIT([duration = 50])
延时指定毫秒——按键之间留出游戏响应时间最常用的函数。

| 参数 | 类型 | 说明 |
|------|------|------|
| duration | INT | 延时毫秒数，可省略（默认 50） |

```ecs
WAIT          # 默认 50ms
WAIT 1000     # 1 秒
```

### TIME(): INT
本次脚本运行已经过的毫秒数（计时/限帧用）。单片机上恒为 0。

| 参数 | 说明 |
|------|------|
| （无参数） | |

```ecs
$start = TIME()
... do something ...
$cost = TIME() - $start
```

---

## 3. 随机

### RAND([max = 100]): INT
返回 `[0, max)` 的随机整数（不包含 max）。

| 参数 | 类型 | 说明 |
|------|------|------|
| max | INT | 上界（不含），可省略（默认 100） |

```ecs
$r = RAND(10)          # 0~9
$w = 500 + RAND(500)
WAIT $w                # 随机延时 500~999ms（两步写法，见"实用要点"）
```

---

## 4. 脚本参数与环境

### ARG(index): STRING
取第 `index` 个脚本参数（从 0 开始）。越界返回空串。

| 参数 | 类型 | 说明 |
|------|------|------|
| index | INT | 参数序号，0 表示第一个参数 |

```ecs
$name = ARG(0)
PRINT $name
```
- CLI 传参：`ezcon 脚本.ecs -- 参数1 参数2`；GUI 运行时也可填参数。

### ENV(name): STRING
读取环境变量，不存在返回空串。

| 参数 | 类型 | 说明 |
|------|------|------|
| name | STRING | 环境变量名 |

```ecs
$home = ENV("HOME")
```

---

## 5. Amiibo

### AMIIBO(index)
切换 Amiibo 槽位（v2.3 槽位选择；ESP32 本地执行 / 其他宿主静默）。
槽位合法范围 0~19，越界静默忽略。

| 参数 | 类型 | 说明 |
|------|------|------|
| index | INT | 槽位号（0~19） |

```ecs
AMIIBO 3
WAIT 500
```

### REBOOT()
请求重启控制台/设备（syscall #18）。当前宿主未实现，编译与运行均静默跳过，不产生任何副作用。

```ecs
REBOOT
```

---

## 6. 图像识别与截屏【桌面，需连接采集卡】

本章能力面向桌面运行；单片机端专注纯按键/延时类自动化（脚本能力在加载期自动识别）。

### @标签名 —— 找图/找色
`@名称` 返回该标签的匹配度（0~100 整数）。标签文件放在脚本同目录 `imglabel/` 下。

| 参数 | 说明 |
|------|------|
| 标签名 | `imglabel/` 目录下的标签文件名（不含扩展名） |

```ecs
$score = @闪光特征
IF @确认按钮 > 80
    A
    WAIT 300
ENDIF
```

### FRAME([x, y, w, h]): STRING
截取当前画面，返回 Base64 PNG 图像。

| 参数 | 类型 | 说明 |
|------|------|------|
| x, y | INT | 区域左上角坐标；四个参数都省略时截取整屏 |
| w, h | INT | 区域宽高 |

```ecs
$shot = FRAME()
$part = FRAME(100, 200, 300, 150)
```

### ROI(img, x, y, w, h): STRING
从一张 Base64 图像中裁出子区域，返回新的 Base64 PNG。
常用于：先 `FRAME()` 截整屏，再对同一张图反复 `ROI` 分析。

| 参数 | 类型 | 说明 |
|------|------|------|
| img | STRING | 源图像（Base64 PNG） |
| x, y | INT | 子区域左上角坐标 |
| w, h | INT | 子区域宽高 |

```ecs
$shot = FRAME()
$head = ROI($shot, 800, 100, 300, 200)
```

### OCR(x, y, w, h) / OCR(x, y, w, h, lang): STRING
识别画面指定区域的文字，返回文本。语言缺省 `chi_sim`（简中）。
首次识别自动按语言初始化引擎，无需手动调用 OCR_INIT。

| 参数 | 类型 | 说明 |
|------|------|------|
| x, y | INT | 识别区域左上角坐标 |
| w, h | INT | 识别区域宽高 |
| lang | STRING | 识别语言（5 参版本）；如 `"chi_sim"`、`"eng"` |

```ecs
$text = OCR(100, 200, 400, 60, "eng")
IF $text != ""
    PRINT $text
ENDIF
```

### OCR_INIT(lang): BOOL
预初始化某语言的识别引擎（使用运行环境的默认模型目录）。
普通脚本直接使用 OCR 即可；本函数用于提前热身、避免首次识别的初始化等待。

| 参数 | 类型 | 说明 |
|------|------|------|
| lang | STRING | 识别语言 |

```ecs
OCR_INIT "chi_sim"
```

### OCR_CONF(): INT
最近一次 OCR 的置信度（0~100）。

| 参数 | 说明 |
|------|------|
| （无参数） | |

```ecs
$t = OCR(0, 0, 400, 60)
$c = OCR_CONF()
IF $c < 60
    PRINT "识别不可靠: " & $t
ENDIF
```

---

## 7. 数组、字符串与转换

### LEN(v): INT
字符串长度或数组元素个数。

| 参数 | 类型 | 说明 |
|------|------|------|
| v | STRING / 数组 | 被测量的字符串或数组 |

```ecs
$n = LEN("abc")        # 3
$m = LEN($arr)         # 数组元素数
```

### APPEND(arr, value)
向数组追加元素，**返回新数组**（原数组保持不变，需要接住返回值）。

| 参数 | 类型 | 说明 |
|------|------|------|
| arr | 数组 | 源数组 |
| value | 与数组元素同类型 | 追加的元素 |

```ecs
$arr = [1, 2, 3]
$arr = APPEND($arr, 4)     # [1, 2, 3, 4]
```

### STRING(v): STRING
转为字符串（整数/小数/布尔均可）。

| 参数 | 类型 | 说明 |
|------|------|------|
| v | 任意数值/布尔/字符串 | 被转换的值 |

```ecs
$s = STRING(42)      # "42"
```

### INT(v): INT
转为整数：数值直接截断取整（`3.9` → `3`）；数字字符串直接解析
（`"123"` → `123`，支持前后空白与正负号）；解析失败时返回 `0`。

| 参数 | 类型 | 说明 |
|------|------|------|
| v | 数值 / STRING | 被转换的值 |

```ecs
$a = INT("123")     # 123
$b = INT(3.9)       # 3
$c = INT("abc")     # 0
```

### ENCODE(bytes, [type = "utf8"]): STRING
把字节数组按编码还原成字符串。

| 参数 | 类型 | 说明 |
|------|------|------|
| bytes | BYTE[] | 字节数组 |
| type | STRING | 编码名：`"utf8"`（默认）或 `"unicode"` |

```ecs
$bytes = [72, 101, 108, 108, 111]
$s = ENCODE($bytes)        # "Hello"
```

### JQ(json, query): STRING
用路径表达式查询 JSON 文本。路径：`.字段名` 取字段、`[序号]` 取数组元素，可连写。
解析失败返回空串。

| 参数 | 类型 | 说明 |
|------|------|------|
| json | STRING | JSON 文本 |
| query | STRING | 路径表达式，如 `.data.list[0].name` |

```ecs
$j = JQ("{\"a\":{\"b\":[10,20]}}", ".a.b[1]")    # "20"
```

---

## 8. 文件与标准流

标准流句柄：`1` = 运行日志、`2` = 错误通道、`0` = 控制台输入。

### FWRITE(handle, data): INT
向目标通道写数据，返回写入长度。
- `handle = 1`：输出到运行日志，行尾 `\` 续行规则与 PRINT 相同；
- `handle = 2`：输出到错误通道；
- `handle >= 3`：写入 `FOPEN` 以 `"w"` / `"a"` 打开的文件句柄（见下文）；写只读句柄或无效句柄返回 -1。

| 参数 | 类型 | 说明 |
|------|------|------|
| handle | INT | 目标通道句柄 |
| data | STRING | 写入的文本 |

```ecs
FWRITE 1, "写进运行日志"
FWRITE 2, "写进错误通道"
```

### FREAD(handle, count): STRING
从目标通道读文本。
- `handle = 0`：从控制台读一行（交互式脚本用；GUI 下无输入源时立即返回空串）；
- `handle >= 3`：读取 `FOPEN` 以 `"r"` 打开的文件句柄（见下文）；读只写句柄或无效句柄返回空串。

| 参数 | 类型 | 说明 |
|------|------|------|
| handle | INT | 来源通道句柄 |
| count | INT | 读取字符数；`0` 或负数表示读全部 |

```ecs
$line = FREAD(0, 0)
```

### 文件句柄族（概览）
`FOPEN(path, mode)` / `FCLOSE(handle)` / `FEOF(handle)` /
`READFILE(path)` / `WRITEFILE(path, data)` / `APPENDFILE(path, data)` /
`FILE_EXISTS(path)` 在桌面端已实现可用，逐个说明见下文各节；
含这些调用的脚本无法导出单片机离线字节码（依赖 PC 宿主能力）。
涉及外部数据时，也可以通过脚本参数（`ARG`）等宿主通道传入。

| 函数 | 参数 | 返回 |
|------|------|------|
| FOPEN | path：STRING 文件路径；mode：STRING 打开方式（`"r"` 读 / `"w"` 写 / `"a"` 追加） | PTR 句柄（失败 -1） |
| FCLOSE | handle：PTR 文件句柄 | - |
| FEOF | handle：PTR 文件句柄 | BOOL 是否到末尾 |
| READFILE | path：STRING 文件路径 | STRING 全部内容 |
| WRITEFILE | path：STRING 文件路径；data：STRING 内容 | - |
| APPENDFILE | path：STRING 文件路径；data：STRING 追加内容 | - |
| FILE_EXISTS | path：STRING 文件路径 | BOOL 是否存在 |

### FOPEN(path, mode): PTR
打开文件，返回文件句柄（PTR）；失败返回 -1，不抛异常。
- `mode` 只接受 `"r"`（读）、`"w"`（覆盖写，文件不存在则创建）、`"a"`（追加写，文件不存在则创建），其它取值一律返回 -1；
- 句柄从 3 起分配（`0` / `1` / `2` 是标准流），文本按 UTF-8 读写；
- 相对路径按宿主进程当前工作目录解析（实现不对路径做任何变换）；
- 每次脚本运行结束时，宿主会关闭所有仍打开的句柄。

| 参数 | 类型 | 说明 |
|------|------|------|
| path | STRING | 文件路径 |
| mode | STRING | 打开方式：`"r"` 读 / `"w"` 覆盖写 / `"a"` 追加写 |

```ecs
$h = FOPEN("data.txt", "r")
IF $h >= 0
    $all = FREAD($h, 0)
    FCLOSE $h
    PRINT $all
ENDIF
```

【桌面】可用；宿主未装配文件能力时按缺省值表降级（`FOPEN` 恒返回 -1）。【单片机】离线导出即报错。

### FCLOSE(handle)
关闭 `FOPEN` 打开的句柄（写句柄在关闭时落盘）。无返回值。
- 句柄 `< 3`（标准流）、未打开或已关闭的句柄：静默忽略，不报错。

| 参数 | 类型 | 说明 |
|------|------|------|
| handle | PTR | `FOPEN` 返回的文件句柄 |

```ecs
$h = FOPEN("run.log", "a")
FWRITE $h, "一行日志"
FCLOSE $h
```

【桌面】可用。【单片机】离线导出即报错。

### FEOF(handle): BOOL
读句柄是否已到文件末尾。
- `"r"` 打开的句柄：按"后面是否还有字符"判定（判定本身不消耗内容），读完返回 `true`；
- `handle = 0`（标准输入）恒为 `false`；
- 写句柄、未打开或已关闭的句柄返回 `true`；判定过程出现异常时同样返回 `true`。

| 参数 | 类型 | 说明 |
|------|------|------|
| handle | PTR | `FOPEN` 返回的文件句柄 |

```ecs
$h = FOPEN("data.txt", "r")
WHILE FEOF($h) == false
    $chunk = FREAD($h, 64)
    PRINT $chunk
END
FCLOSE $h
```

【桌面】可用；无文件能力时降级为 `false`。【单片机】离线导出即报错。

### READFILE(path): STRING
读整个文件的文本（UTF-8）。std 组合实现：`FOPEN(path, "r")` → `FREAD(h, 0)` → `FCLOSE(h)`。
- 文件不存在或打开失败时返回空串，不报错——因此"空文件"与"读不到"无法区分，需要区分时先判断 `FILE_EXISTS`。

| 参数 | 类型 | 说明 |
|------|------|------|
| path | STRING | 文件路径 |

```ecs
$text = READFILE("config.txt")
PRINT $text
```

【桌面】可用；无文件能力时降级为空串。【单片机】离线导出即报错。

### WRITEFILE(path, data)
覆盖写整个文件（UTF-8）：文件不存在则创建，存在则整体覆盖。std 组合实现：`FOPEN(path, "w")` → `FWRITE(h, data)` → `FCLOSE(h)`。无返回值。
- 打开或写入失败时静默无效果（不报错），需要确认时用 `FILE_EXISTS` 复核。

| 参数 | 类型 | 说明 |
|------|------|------|
| path | STRING | 文件路径 |
| data | STRING | 写入的文本 |

```ecs
WRITEFILE "out.txt", "第一行"
```

【桌面】可用。【单片机】离线导出即报错。

### APPENDFILE(path, data)
在文件末尾追加文本（UTF-8）：文件不存在则创建。std 组合实现：`FOPEN(path, "a")` → `FWRITE(h, data)` → `FCLOSE(h)`。无返回值。
- 不自动换行：`WRITEFILE("a.txt", "line1")` 之后再 `APPENDFILE("a.txt", "line2")`，读回的是 `line1line2`；需要换行时自行在 `data` 里带上换行（字符串里换行的具体写法以实现为准）；
- 打开或写入失败时静默无效果（不报错）。

| 参数 | 类型 | 说明 |
|------|------|------|
| path | STRING | 文件路径 |
| data | STRING | 追加的文本 |

```ecs
WRITEFILE "a.txt", "line1"
APPENDFILE "a.txt", "line2"
$text = READFILE("a.txt")     # "line1line2"
```

【桌面】可用。【单片机】离线导出即报错。

### FILE_EXISTS(path): BOOL
判断文件是否存在。
- 按 .NET `File.Exists` 语义：目录返回 `false`，路径为空或非法同样返回 `false`，不报错。

| 参数 | 类型 | 说明 |
|------|------|------|
| path | STRING | 文件路径 |

```ecs
$ok = FILE_EXISTS("config.txt")
IF $ok == true
    $text = READFILE("config.txt")
    PRINT $text
ENDIF
```

【桌面】可用；无文件能力时降级为 `false`。【单片机】离线导出即报错。

---

## 9. ONNX 推理实验【桌面，GUI 已内置推理能力】

> 实验功能。脚本带 VISION 标记，面向桌面运行；单片机加载期即识别为桌面专属脚本。
> 推理结果与具体模型强相关，模型文件由运行环境提供。

### NET_LOAD(path): PTR
加载 ONNX 模型，返回会话句柄（PTR）；失败返回 -1。

| 参数 | 类型 | 说明 |
|------|------|------|
| path | STRING | 模型文件路径 |

```ecs
$net = NET_LOAD("models/demo.onnx")
```

### NET_SCALE(tensor, scale, offset): PTR
对张量做逐元素仿射变换 `v * scale + offset`（如 PP-OCR 归一化），返回新张量句柄（PTR）。

| 参数 | 类型 | 说明 |
|------|------|------|
| tensor | PTR | NET_IMAGE / PPOCR_TENSOR 返回的张量句柄 |
| scale | DOUBLE | 乘法系数 |
| offset | DOUBLE | 加法偏移 |

```ecs
$t = NET_SCALE($img, 1.0 / 255, -0.25)
```

### NET_RUNH(net, tensor): INT
把张量句柄送入模型推理，返回**输出元素个数**（失败返回 0）。

| 参数 | 类型 | 说明 |
|------|------|------|
| net | PTR | NET_LOAD 返回的会话句柄 |
| tensor | PTR | 张量句柄 |

```ecs
$n = NET_RUNH($net, $t)
```

### NET_OUT(index): DOUBLE
读取最近一次推理输出的第 `index` 个元素（越界返回 0）。

| 参数 | 类型 | 说明 |
|------|------|------|
| index | INT | 输出元素下标（从 0 开始） |

设计为"标量协议"：先跑 NET_RUNH 拿个数，再逐个 NET_OUT 读取。

```ecs
IF $net >= 0
    $n = NET_RUNH($net, $t)
    $i = 0
    WHILE $i < $n
        $v = NET_OUT($i)
        PRINT $v
        $i = $i + 1
    END
ENDIF
```

### NET_IMAGE(x, y, w, h, rw, rh [, mode]): INT
抓当前画面（负坐标 = 全帧，正坐标 = ROI），缩放到 rw×rh 并转成张量，返回**张量句柄**（失败 0）。
大数组驻留宿主侧，脚本只见句柄。

| 参数 | 类型 | 说明 |
|------|------|------|
| x, y, w, h | INT | 采集区域；负值 = 全帧 |
| rw, rh | INT | 目标尺寸（多数 CNN 要求 32 的倍数） |
| mode | STRING | `"gray"`（[1,1,rh,rw]，缺省）、`"rgb"`（[1,3,rh,rw]，CHW）或 `"letter"`（YOLO letterbox：等比缩放至目标内、居中、四周垫 114 灰，RGB 通道）；`"rgb"`/`"gray"` 可加 `'c'` 后缀（如 `"rgbc"`）改为 cover 缩放 + 居中裁剪——不变形不垫边，分类模型常规 |

```ecs
$img = NET_IMAGE(-1, -1, -1, -1, 640, 640, "rgb")
```

也有 base64 版重载：`NET_IMAGE($imgB64, rw, rh [, mode])`（图像来自 CAPTURE/ROI 结果）。

### NET_SCALE(tensor, scale, offset): INT
逐元素变换 t2 = t·scale + offset，返回新张量句柄（原张量不变）。归一化在此组合。

```ecs
$t = NET_SCALE($img, 0.003921568627, 0.0)    # 0-255 → 0-1
```

### NET_RUNH(net, tensor): INT
以句柄张量为输入推理，返回输出元素个数（失败 0）。输出仍用 NET_OUT(i) 逐元素读取。

```ecs
$n = NET_RUNH($net, $t)
```

### NET_FREE(handle): INT
释放张量句柄（长脚本建议显式释放；会话结束宿主统一回收）。

### NET_UNLOAD(net): INT
卸载模型会话。

### NET_ARGMAX(row): INT
读取最近一次推理输出第 `row` 行中**概率最大的列下标**（分类/序列模型的逐行解码原语；
越界或无输出历史返回 -1）。**末维 = 类别维**：`[1,T,C]` 按 T 行 C 列逐行取；
向量输出 `[1,N]`（或 `[N]`）按 1 行 N 列——分类 logits 直接 `NET_ARGMAX(0)` 得类别。
PP-OCR rec 的 `[1,T,C]` 输出即按此逐帧取字符下标，或直接用 std `CTC_FOLD`（数字子集，
宿主加速）/ std `PP_OCR_TEXT`（整字典，标签表层）一次折叠。

### NET_ROWS(): INT
最近一次推理输出的行数（末维 = 类别维：`[1,T,C]` → T、`[1,N]` → 1；无输出历史返回 0）。

### NET_NORM(tensor, mean, std): PTR
逐通道归一化 `(x - mean[c]) / std[c]`（ResNet 类模型的硬需求），返回新张量句柄（失败 -1）。
通道号由宿主按张量形状推断（rank≥4 取 shape[1]，rank=3 取 shape[0]，rank<3 退化为全局仿射）；
mean/std 长度须为 1 或等于通道数。`/255` 量程折叠留给 NET_SCALE 链式承担——每步都是通用原语。

```ecs
$t = NET_SCALE(NET_IMAGE($img, 224, 224, "rgbc"), 1.0 / 255, 0)
$t = NET_NORM($t, [0.485, 0.456, 0.406], [0.229, 0.224, 0.225])
```

### NET_LABELS(path): INT
加载分类标签/字典文件，返回标签数；失败 -1（含文件不存在/空文件）。重复加载整体替换。
**字典级语义：行号即索引**——逐行原样占位（空行/空白字符行也是条目，如 PP-OCR 字典
首行的全角空格），仅去行尾 CR 与文件末尾换行。纯字符串处理，不依赖推理能力。

### NET_LABEL(index): STRING
第 `index` 个标签；未加载 / 越界返回 ""。CTC 字典配合：class id c → `NET_LABEL(c - 1)`（blank 占位）。

### PP-OCR det 文本找框（std 配方 PP_DET_FIND + DET_* 访问器）
det 全图推理**一次**找齐全部文本框（变动布局/未知文本位置的正解；固定 ROI 场景不必用），
再对每框跑 rec 配方：

```ecs
$det = NET_LOAD("det.onnx")                        # 部署约定名（代码不绑定模型代际）
$c = PP_DET_FIND($det, $frame, 0, 0, 1920, 1080)   # 返回框数（帧形态重载同 rec 配方）
$i = 0
WHILE $i < DET_COUNT()
    $n = PP_OCR_INFER($rec, $frame, DET_X($i), DET_Y($i), DET_W($i), DET_H($i), _REC_H)
    $t = CTC_FOLD(0, "0123456789", _DIGITS_BASE)   # 窗口起点随模型代际指定（见下）
    PRINT $t
    $i = $i + 1
END
```

- 预处理：限边缩放（长边 960、32 对齐，小图不放大）→ det 归一化（`PPOCR_NORM "det"`）；
  几何（scale/rw/rh）由 std 配方计算并传给洞——宿主不做任何形状假设。
- `__DET_BOXES__(thresh, scale, roiX, roiY, mapW, mapH)`：阈值二值化 + 水平膨胀（1×15
  愈合同行间隙）+ 连通域 + unclip（PaddleOCR 同式，v1 ratio=1.0；ratio=2.0 会把大框
  扩成巨型 rec 输入——上调前先加框尺寸护栏）。框按阅读序（y 优先 x）缓存。
- 访问器越界返回 -1；`DET_COUNT` 未找过为 0。完整用法见参考示例
  `examples/ppocr-det-find.ecs`（全页 det → 逐框 rec，收集页面数字与文本行）。

std 侧已备好的 PP-OCR rec 配方（模型/字典为外部资产，命名约定见 `test/assets/README.md`；
代码不绑定模型代际）：`PP_OCR_INFER(net, x, y, w, h, recH): INT`——通用推理步骤（采集 → rec
宽度换算 → 归一化 → 推理，输出驻留宿主，解码自由组合）；`PP_OCR_DIGITS(net, base, x, y, w, h, recH):
STRING`（数字子集窗口，宿主 CTC_FOLD 加速；`base` = '0' 的 class 下标，由脚本按模型代际
指定——PP-OCRv6 字典数字在表头（33 起）、v5 在表尾（16163 起），std 不钉任何代际常数）；
`PP_OCR_TEXT(net, x, y, w, h, dictPath, recH): STRING`（整字典文本，标签表层逐帧解码，
如宝可梦状态页名称识别；加载字典会整体替换 NET_LABELS 全局表）。
`recH` = rec 模型的输入行高，同为代际常数由调用方显式传（PP-OCRv6 资产 48、v5 旧资产 32；
喂错行高 onnxruntime 直接 INVALID_ARGUMENT，OpenCV DNN 不校验形状会静默产出劣化结果）。
三者均有**共享采集重载**（第二参传 `STRING` 整帧 base64，如 `FRAME()` 结果）：
同帧多区域只采集一次，逐区域 `__ROI__` 裁剪在宿主内完成（ROI 走桌面参考回落
`DesktopVisionService`，与采集路径共享裁剪核，零装配可用）——宝可梦状态页示例
7 区域仅采集 1 帧。

数字窗口下标自查（模型代际无关的通用写法，`NET_LABELS` 返回行数）：

```ecs
$count = NET_LABELS($dict)
$i = 0
WHILE $i < $count AND NET_LABEL($i) != "0"
    $i = $i + 1
END
# $i < $count 时：$i = '0' 的行号，class 下标 = $i + 1（blank 占 0）
```

### NET_IMAGE_FILE(path, rw, rh [, mode]): PTR
本地图像文件 → 同 `NET_IMAGE` 管线（mode 词表相同，含 `"letter"` 与 `'c'` 裁剪后缀），
返回张量句柄（失败 0）。与采集版互补：采集走 `NET_IMAGE`，flow/离线图片走本函数。

完整分类链路（ResNet 类模型）：

```ecs
$net = NET_LOAD("resnet18.onnx")
$t = NET_SCALE(NET_IMAGE_FILE("test.png", 224, 224, "rgbc"), 1.0 / 255, 0)
$t = NET_NORM($t, [0.485, 0.456, 0.406], [0.229, 0.224, 0.225])
NET_RUNH $net, $t
NET_LABELS "imagenet_classes.txt"
$label = NET_LABEL(NET_ARGMAX(0))
PRINT $label
```

### YOLO26 检测（std 配方 YOLO_DETECT + YOLO_* 访问器）
面向 **YOLO26 端到端导出**（Ultralytics 默认导出即端到端，免 NMS）：
输出 `[1,300,6]` = `[x1, y1, x2, y2, conf, class_id]`，坐标在 640×640 letterbox 空间。
argmax 已由模型内部完成（列语义异质），NET_ARGMAX 不适用——解码走 std 配方 + 宿主加速洞：

```ecs
$net = NET_LOAD("models/yolo26n.onnx")
$c = YOLO_DETECT($net, 100, 80, 400, 300, 0.5)   # 返回命中数（输出缺失/非端到端形状 → -1）
$i = 0
WHILE $i < YOLO_COUNT()
    $cls = YOLO_CLS($i)
    $x = YOLO_X1($i)
    PRINT $cls
    $i = $i + 1
END
```

- `YOLO_DETECT(net, x, y, w, h, thresh): INT`——采集 ROI → letterbox → 归一化 → 推理 → 解码，
  返回命中数。逆映射 + 内容区裁剪已完成，访问器直接给屏幕坐标。
  端到端 stride 校验（输出元素数 / 行数 ≠ 6 → -1，防 `end2end=False` 导出错位解码）在配方层。
- `YOLO_COUNT()`——最近一次解码的命中数（未解码为 0）。
- `YOLO_CLS(i): INT` / `YOLO_SCORE(i): DOUBLE` / `YOLO_X1(i)` `YOLO_Y1(i)` `YOLO_X2(i)` `YOLO_Y2(i): INT`——
  按**命中列表**下标读取（非原始 300 行）；坐标裁剪回 ROI 内容区（Ultralytics predict 同约定）；
  访问器越界返回 -1（分数 -1.0）。
- 想自实现解码策略：`NET_ROWS` + `NET_OUT(i*6+j)` 扁平寻址原始输出。

完整示例见 `examples/pokemon-stats.ecs`（PP-OCRv6 rec 识别宝可梦状态页并计算能力值）。

### DET_COUNT(): INT
最近一次 det 找框（std 配方 `PP_DET_FIND` / 洞 `__DET_BOXES__`）缓存的框数。
- 每次找框都会先清空缓存再重填，所以读到的永远是**最近一次**找框的结果；从未找过、或最近一次找框失败（返回 -1）时为 0；
- 缓存按阅读序排列（先比 y 再比 x），访问器下标从 0 开始。

| 参数 | 说明 |
|------|------|
| （无参数） | |

```ecs
$net = NET_LOAD("models/det.onnx")
$count = PP_DET_FIND($net, 0, 0, 1920, 1080)
$i = 0
WHILE $i < DET_COUNT()
    $x = DET_X($i)
    PRINT $x
    $i = $i + 1
END
```

【桌面】可用；推理原生缺失时降级为 0。【单片机】桌面专属能力，离线导出即报错。

### DET_X(index): INT
第 `index` 个框（阅读序，下标从 0 开始）左上角的屏幕 X 坐标。
- 坐标 = det 输出框 ÷ 缩放 + ROI 偏移，并已做 unclip 外扩（外扩量由框自身的宽高算出，不是固定像素），所以框可能略微超出 ROI 画布；
- det 输出里宽或高不足 3 像素的框在找框阶段就被丢弃，不会进入缓存；
- 下标越界（负数或 `>= DET_COUNT()`）返回 -1。

| 参数 | 类型 | 说明 |
|------|------|------|
| index | INT | 框下标（阅读序，从 0 开始） |

```ecs
$net = NET_LOAD("models/det.onnx")
$count = PP_DET_FIND($net, 0, 0, 1920, 1080)
$x = DET_X(0)      # 第 0 个框的左上角 X
PRINT $x
```

【桌面】可用；推理原生缺失时降级为 -1。【单片机】桌面专属能力，离线导出即报错。

### DET_Y(index): INT
第 `index` 个框（阅读序，下标从 0 开始）左上角的屏幕 Y 坐标。坐标换算、外扩、越界规则与 `DET_X` 相同（越界返回 -1）。

| 参数 | 类型 | 说明 |
|------|------|------|
| index | INT | 框下标（阅读序，从 0 开始） |

```ecs
$net = NET_LOAD("models/det.onnx")
$count = PP_DET_FIND($net, 0, 0, 1920, 1080)
$y = DET_Y(0)      # 第 0 个框的左上角 Y
PRINT $y
```

【桌面】可用；推理原生缺失时降级为 -1。【单片机】桌面专属能力，离线导出即报错。

### DET_W(index): INT
第 `index` 个框（阅读序，下标从 0 开始）的宽度（像素，已含外扩量）。越界返回 -1。

| 参数 | 类型 | 说明 |
|------|------|------|
| index | INT | 框下标（阅读序，从 0 开始） |

```ecs
$net = NET_LOAD("models/det.onnx")
$count = PP_DET_FIND($net, 0, 0, 1920, 1080)
$w = DET_W(0)      # 第 0 个框的宽
PRINT $w
```

【桌面】可用；推理原生缺失时降级为 -1。【单片机】桌面专属能力，离线导出即报错。

### DET_H(index): INT
第 `index` 个框（阅读序，下标从 0 开始）的高度（像素，已含外扩量）。越界返回 -1。

| 参数 | 类型 | 说明 |
|------|------|------|
| index | INT | 框下标（阅读序，从 0 开始） |

```ecs
$net = NET_LOAD("models/det.onnx")
$count = PP_DET_FIND($net, 0, 0, 1920, 1080)
$h = DET_H(0)      # 第 0 个框的高
PRINT $h
```

【桌面】可用；推理原生缺失时降级为 -1。【单片机】桌面专属能力，离线导出即报错。

### YOLO_COUNT(): INT
最近一次 YOLO 解码（std 配方 `YOLO_DETECT` / 洞 `__YOLO_DECODE__`）缓存的命中数。
- 每次解码都会先清空缓存再重填，所以读到的永远是**最近一次**解码的结果；从未解码、或最近一次解码失败（返回 -1）时为 0；
- 命中保持模型输出的行序（实现不做排序），访问器下标从 0 开始；
- 注意：`YOLO_DETECT` 在推理没有输出（返回 0）或 stride 校验不符（返回 -1）时会提前返回、**不刷新缓存**，此时 `YOLO_COUNT()` 仍是上一次解码留下的结果。

| 参数 | 说明 |
|------|------|
| （无参数） | |

```ecs
$net = NET_LOAD("models/yolo26n.onnx")
$count = YOLO_DETECT($net, 100, 80, 400, 300, 0.5)
$i = 0
WHILE $i < YOLO_COUNT()
    $cls = YOLO_CLS($i)
    PRINT $cls
    $i = $i + 1
END
```

【桌面】可用；推理原生缺失时降级为 0。【单片机】桌面专属能力，离线导出即报错。

### YOLO_CLS(index): INT
第 `index` 个命中的类别 id（模型输出第 6 列，截断为整数）。下标越界返回 -1。

| 参数 | 类型 | 说明 |
|------|------|------|
| index | INT | 命中下标（输出行序，从 0 开始） |

```ecs
$net = NET_LOAD("models/yolo26n.onnx")
$count = YOLO_DETECT($net, 100, 80, 400, 300, 0.5)
$cls = YOLO_CLS(0)     # 第 0 个命中的类别 id
PRINT $cls
```

【桌面】可用；推理原生缺失时降级为 -1。【单片机】桌面专属能力，离线导出即报错。

### YOLO_SCORE(index): DOUBLE
第 `index` 个命中的置信度（模型输出第 5 列，原样返回）。下标越界返回 -1.0。

| 参数 | 类型 | 说明 |
|------|------|------|
| index | INT | 命中下标（输出行序，从 0 开始） |

```ecs
$net = NET_LOAD("models/yolo26n.onnx")
$count = YOLO_DETECT($net, 100, 80, 400, 300, 0.5)
$score = YOLO_SCORE(0)     # 第 0 个命中的置信度
PRINT $score
```

【桌面】可用；推理原生缺失时降级为 -1.0。【单片机】桌面专属能力，离线导出即报错。

### YOLO_X1(index): INT
第 `index` 个命中框左上角的屏幕 X 坐标。
- 坐标已完成 letterbox → 屏幕的逆映射（`(v - pad) / scale + roi`），并按最近一次 `"letter"` 模式 `NET_IMAGE` 的内容区裁剪（没有 letter 图像时不裁剪），四舍五入后取整；
- 下标越界返回 -1。

| 参数 | 类型 | 说明 |
|------|------|------|
| index | INT | 命中下标（输出行序，从 0 开始） |

```ecs
$net = NET_LOAD("models/yolo26n.onnx")
$count = YOLO_DETECT($net, 100, 80, 400, 300, 0.5)
$x1 = YOLO_X1(0)     # 第 0 个命中框的左上角 X
PRINT $x1
```

【桌面】可用；推理原生缺失时降级为 -1。【单片机】桌面专属能力，离线导出即报错。

### YOLO_Y1(index): INT
第 `index` 个命中框左上角的屏幕 Y 坐标。换算、裁剪与越界规则同 `YOLO_X1`（越界返回 -1）。

| 参数 | 类型 | 说明 |
|------|------|------|
| index | INT | 命中下标（输出行序，从 0 开始） |

```ecs
$net = NET_LOAD("models/yolo26n.onnx")
$count = YOLO_DETECT($net, 100, 80, 400, 300, 0.5)
$y1 = YOLO_Y1(0)     # 第 0 个命中框的左上角 Y
PRINT $y1
```

【桌面】可用；推理原生缺失时降级为 -1。【单片机】桌面专属能力，离线导出即报错。

### YOLO_X2(index): INT
第 `index` 个命中框右下角的屏幕 X 坐标。换算、裁剪与越界规则同 `YOLO_X1`（越界返回 -1）。

| 参数 | 类型 | 说明 |
|------|------|------|
| index | INT | 命中下标（输出行序，从 0 开始） |

```ecs
$net = NET_LOAD("models/yolo26n.onnx")
$count = YOLO_DETECT($net, 100, 80, 400, 300, 0.5)
$x2 = YOLO_X2(0)     # 第 0 个命中框的右下角 X
PRINT $x2
```

【桌面】可用；推理原生缺失时降级为 -1。【单片机】桌面专属能力，离线导出即报错。

### YOLO_Y2(index): INT
第 `index` 个命中框右下角的屏幕 Y 坐标。换算、裁剪与越界规则同 `YOLO_X1`（越界返回 -1）。

| 参数 | 类型 | 说明 |
|------|------|------|
| index | INT | 命中下标（输出行序，从 0 开始） |

```ecs
$net = NET_LOAD("models/yolo26n.onnx")
$count = YOLO_DETECT($net, 100, 80, 400, 300, 0.5)
$y2 = YOLO_Y2(0)     # 第 0 个命中框的右下角 Y
PRINT $y2
```

【桌面】可用；推理原生缺失时降级为 -1。【单片机】桌面专属能力，离线导出即报错。

---

## 声音匹配【桌面 GUI，需连接游戏音频】

先保存入口 ECS，并连接主窗口的游戏音频。声音标签放在**入口脚本旁**的 `audiolabel` 文件夹里；制作步骤、自动创建目录和排错见[声音标签](AudioLabels.md#第一次在-ecs-中使用)。

```text
我的脚本/
├─ test.ecs
└─ audiolabel/
   └─ 医疗.audiolabel/
      ├─ label.json
      └─ audio.wav
```

函数只填制作时的名称 `"医疗"`，不填路径、`.audiolabel` 后缀或 `@`。名称与标签内部名称须完全一致，包括大小写。导入的子脚本也以入口 ECS 所在目录为准。换电脑时，将 ECS 和整个 `audiolabel` 一起复制；不要把脚本放在标签文件夹内部。

匹配模板支持 **0.15～10 秒**且必须有有效声音特征。这是一次匹配所需的样本长度；识别可以持续到卸载或脚本结束，没有内置监听时长或超时。

### AUDIO_LOAD(labelName: STRING)

加载样本、建立本轮后台识别后继续下一条语句，不等待命中。按键、普通 `WAIT` 和循环期间都持续匹配。开始识别前的声音不计入本轮；加载文件和准备模板本身需要时间，需在目标操作前调用。

可写 `AUDIO_LOAD "医疗"` 或 `AUDIO_LOAD("医疗")`，无返回值。同名重复加载会报错，先 `AUDIO_UNLOAD` 才能开始新一轮；不同名称可同时加载，各自保留峰值。

### AUDIO_SCORE(labelName: STRING): INT

立即读取本次成功 `LOAD` 后**已完成分析的累计最高相似度**，返回 **INT，范围 0～100**。百分制分数统一向下取整：84.9 得到 84，85.0 得到 85。读取不等待新声音、不进行现场分析、不清零、不消费结果，也不停止识别。

- 尚未产生第一个完整模板的分析结果时返回初始 `0`。此时的 0 表示尚无得分；完成分析的静音也可以得 0。
- 分数依次为 60、92、40 时，累计最高分仍为 92。声音结束或经过 15 秒后，只要输入持续有效，峰值仍然保留。
- 没有新得分时重复读取仍返回已保存峰值。要保留不同轮次的结果，先存入脚本变量，再卸载重载。
- 未加载或已经卸载、输入断线、后台分析失败时明确报错，不用 0 或旧高分掩盖错误。

脚本用 `IF AUDIO_SCORE("医疗") >= 85` 自己决定动作。85 是待校准的示例阈值；测试窗口的分数、峰值和命中记录采用同一取整规则，阈值也为整数。窗口阈值不会自动写入脚本。分数是相似度，不是概率。

### AUDIO_UNLOAD(labelName: STRING)

停止该名称的后台识别，释放模板、待处理音频和本轮分数，无返回值。未加载或已卸载时调用会报错。之后重新 `AUDIO_LOAD` 从初始 0 开始，不继承旧声音或旧峰值。

`BREAK` 只退出循环，识别继续到 `UNLOAD`。正常结束、运行异常或点击停止脚本时，程序自动清理本次运行的全部音频监听及后台任务，保留共享音频源连接。

### 示例：边操作边识别，命中后执行五次 B

先连接游戏音频和手柄，准备名为“医疗”的标签。此例未命中时持续按 A；命中后按 B 五次，退出外层循环，再卸载。循环中的 `WAIT 800` 由脚本决定检查节奏，后台识别不会修改等待时长或自动打断按键。

```ecs
AUDIO_LOAD "医疗"
FOR
    IF AUDIO_SCORE("医疗") >= 85
        FOR 5
            B
            WAIT 800
        NEXT
        BREAK
    ENDIF
    A
    WAIT 800
NEXT
AUDIO_UNLOAD "医疗"
```

完整文件：[audio-load-score.ecs](../examples/audio-load-score.ecs)。刚加载后的首轮 IF 可以直接读取 0；目标声音达到阈值后，脚本执行到下一次 IF 才响应。

### 示例：观察 8 秒并打印峰值

无需手柄。8 秒由脚本的 `WAIT` 指定；读取只包含当时已算完的结果，不会等排队音频补算，也不会增加宽限时间。

```ecs
AUDIO_LOAD "医疗"
PRINT "开始识别，请在接下来的 8 秒内触发目标声音"
WAIT 8000
$score = AUDIO_SCORE("医疗")
PRINT "本轮已完成分析的最高分：" & $score
IF $score >= 85
    PRINT "达到示例阈值"
ELSE
    PRINT "尚未达到示例阈值"
ENDIF
AUDIO_UNLOAD "医疗"
```

完整文件：[audio-observe.ecs](../examples/audio-observe.ecs)。如果声音刚在读取前响起，后台可能尚未完成匹配；需要更多观察时间时，由脚本作者调整普通 WAIT 或检查流程。

### 示例：卸载后重新开始一轮

```ecs
AUDIO_LOAD "医疗"
PRINT "第一轮开始，请触发目标声音"
WAIT 8000
$first = AUDIO_SCORE("医疗")
PRINT "第一轮最高分：" & $first
AUDIO_UNLOAD "医疗"

AUDIO_LOAD "医疗"
$initial = AUDIO_SCORE("医疗")
PRINT "第二轮初始分数：" & $initial
PRINT "第二轮开始，请再次触发目标声音"
WAIT 8000
$second = AUDIO_SCORE("医疗")
PRINT "第二轮最高分：" & $second
AUDIO_UNLOAD "医疗"
```

完整文件：[audio-reload.ecs](../examples/audio-reload.ecs)。第一轮结果保存在 `$first`，第二轮只统计重新加载后的新音频。

输入断线、重连、无效采样或后台积压使该轮识别失效。错误在后续音频调用或脚本正常结束检查时报告；脚本出错或停止均会清理资源。不能用降低阈值解决标签路径或采集错误，详见[常见报错排查](AudioLabels.md#常见报错排查)。

CLI 和单片机宿主未提供后台音频能力，会明确拒跑；不含音频调用的脚本保持原有运行条件。缓存上限、时间边界和算法说明见[识别生命周期与限制](AudioLabels.md#ecs-识别生命周期与限制)。

## 10. 实用要点

1. **PRINT/ALERT 的参数是"文本片段"**：`$变量`、`"字符串"`、`&` 拼接直接可用；
   函数调用（如 `ARG(0)`）、数组索引（如 `$a[0]`）的结果先存入变量再打印。
2. **APPEND 返回新数组**：写 `$a = APPEND($a, 1)` 让追加生效。
3. **INT 兼顾数值与字符串**：`INT(3.9)` 截断为 `3`，`INT("123")` 解析为 `123`，
   解析失败时返回 `0`。
4. **布尔值传参两步走**：先存入 BOOL 变量（`$flag = 1 > 0`），再传入函数。
5. **`\` 结尾 = 续行**：PRINT/ALERT/FWRITE 的文本以反斜杠结尾时，下一段输出接在同一行。
6. **OCR 自动初始化**：`OCR(...)` 按语言自动初始化引擎；OCR_INIT 用于提前热身。
7. **桌面/单片机各展所长**：含 `@标签`、`FRAME`、`OCR`、`ROI`、`NET_*` 的脚本面向桌面运行；
   单片机端专注纯按键/延时自动化（加载期即识别脚本类型）。
8. **随机延时分两步**：`$w = 500 + RAND(500)` → `WAIT $w`。

---

## 11. 函数速查表

| 函数 | 作用 | 返回 | 桌面 | 单片机 |
|------|------|------|:----:|:------:|
| PRINT([msg]) | 输出日志 | - | ✔ | ✔ |
| ALERT(msg) | 弹出提醒 | - | ✔ | 静默 |
| BEEP(freq, ms) | 蜂鸣（仅 Windows） | - | ✔ | 静默 |
| WAIT([ms=50]) | 延时 | - | ✔ | ✔ |
| TIME() | 运行经过毫秒 | INT | ✔ | 恒 0 |
| RAND([max=100]) | 随机整数 [0,max) | INT | ✔ | ✔ |
| ARG(i) | 第 i 个脚本参数 | STRING | ✔ | ✔ |
| ENV(name) | 环境变量 | STRING | ✔ | ✔ |
| AMIIBO(i) | 切换 Amiibo 槽位（0~19，越界静默） | - | ✔ | ✔ |
| REBOOT() | 请求重启（当前静默跳过） | - | 静默 | 静默 |
| LEN(v) | 字符串/数组长度 | INT | ✔ | ✔ |
| APPEND(arr, v) | 追加元素（返回新数组） | ARRAY | ✔ | ✔ |
| STRING(v) | 转字符串 | STRING | ✔ | ✔ |
| INT(v) | 转整数（数值截断/数字字符串解析） | INT | ✔ | ✔ |
| ENCODE(bytes,[enc]) | 字节数组 → 字符串 | STRING | ✔ | — |
| JQ(json, path) | JSON 查询 | STRING | ✔ | — |
| @标签名 | 图像匹配度 | INT | ✔ | 镜像拒跑 |
| FRAME([x,y,w,h]) | 截屏 Base64 PNG | STRING | ✔ | 镜像拒跑 |
| ROI(img,x,y,w,h) | 裁剪图像 | STRING | ✔ | 镜像拒跑 |
| OCR(x,y,w,h[,lang]) | 识别文字 | STRING | ✔ | 镜像拒跑 |
| OCR_INIT(lang) | 预初始化识别引擎 | BOOL | ✔ | 镜像拒跑 |
| OCR_CONF() | 最近识别置信度 | INT | ✔ | — |
| AUDIO_LOAD(name) | 开启标签后台识别 | - | GUI ✔ | 拒跑 |
| AUDIO_SCORE(name) | 本轮累计最高相似度 0～100，向下取整 | INT | GUI ✔ | 拒跑 |
| AUDIO_UNLOAD(name) | 停止识别并释放本轮结果 | - | GUI ✔ | 拒跑 |
| FWRITE(h, data) | 写通道（1 日志 / 2 错误） | INT | ✔ | ✔ |
| FREAD(h, count) | 读通道（h=0 读一行输入） | STRING | ✔ | 空串 |
| FOPEN/FCLOSE/FEOF | 文件句柄（r/w/a 打开，FOPEN 失败 -1） | PTR/-/BOOL | ✔ | 导出拒绝 |
| READFILE/WRITEFILE/APPENDFILE/FILE_EXISTS | 整文件读 / 覆盖写 / 追加写 / 存在判断 | STRING/-/-/BOOL | ✔ | 导出拒绝 |
| NET_LOAD(path) | 加载 ONNX 模型 | PTR | ✔ | 镜像拒跑 |
| NET_RUNH(net, tensor) | 推理，返回输出个数 | INT | ✔ | 镜像拒跑 |
| NET_OUT(i) | 读第 i 个输出 | DOUBLE | ✔ | 镜像拒跑 |
| NET_ARGMAX(row) | 第 row 行最大概率列下标（末维=类别维） | INT | ✔ | 镜像拒跑 |
| NET_ROWS() | 最近输出行数 | INT | ✔ | 镜像拒跑 |
| NET_NORM(t, mean, std) | 逐通道归一化，返回新张量 | PTR | ✔ | 镜像拒跑 |
| NET_LABELS(path)/NET_LABEL(i) | 标签表加载/按索引取类名 | INT/STRING | ✔ | — |
| PP_DET_FIND(net,x,y,w,h)/DET_COUNT/DET_X/Y/W/H(i) | det 找框（阅读序），返回框数 | INT | ✔ | 镜像拒跑 |
| YOLO_DETECT(net,x,y,w,h,thresh) | YOLO26 端到端检测，返回命中数 | INT | ✔ | 镜像拒跑 |
| YOLO_COUNT()/CLS/SCORE/X1/Y1/X2/Y2(i) | 读最近解码命中（屏幕坐标） | INT/DOUBLE | ✔ | 镜像拒跑 |

> - 桌面 = GUI / CLI 运行；单片机 = 编译 .ecx 烧录运行。
> - "镜像拒跑"：桌面专属能力在镜像中带有标记，单片机加载期即识别并拒绝运行——确保桌面/单片机脚本各得其所。
> - "静默"：调用不产生任何效果、不报错。
> - "—"：该平台未提供此函数。
> - "导出拒绝"：脚本只要调用了该函数，离线导出单片机字节码就会失败（依赖 PC 宿主能力）。
