# 伊机控 ECS 脚本语言说明

伊机控ECS脚本语言是基于现代编译器技术设计的自动化脚本语言，兼容v1脚本格式并进行了全面升级。

## 语言特点

- **行式语法**: 脚本按行分隔，每行作为完整语句
- **块式结构**: if/for/func等支持多行代码块
- **现代设计**: 完整的词法分析、语法分析、语义绑定、AST生成
- **类型安全**: 支持整数、布尔、字符串、数组、结构体等数据类型
- **扩展性强**: 支持FFI模块扩展和库导入

## 编码规范

- **关键字**: 全大写（IF、FOR、FUNC等）或全小写，不支持混合大小写
- **逻辑运算符**: 全小写（and、or、not）
- **内置函数**: 全大写（PRINT、ALERT、TIME等）
- **变量命名**: 以 `$` 开头，区分大小写，支持中文字符

---

## 第一部分：基础入门

### 1.1 注释

使用 `#` 符号添加单行注释，注释从 `#` 开始到行尾。

```ecs
# 这是单行注释
$a=1  # 也可以在代码后面添加注释
```

### 1.2 输出函数

#### PRINT - 控制台输出

`PRINT` 和 `ALERT` 是输出语句。用 `&` 分隔各段，裸文本无需引号。只有整段为变量（含 `@` 外部变量）或常量时才取值。函数调用、算式和数组索引按原文输出。要保留段首尾的空格，或输出字面量 `&`、`$变量名`，请给该段加引号。

```ecs
# 输出文本（引号可选）
PRINT Hello World
PRINT "Hello World"

# 输出变量
$count = 10
PRINT $count

# 使用 & 连接文本和变量
PRINT 总数: & $count & 个对象
# 输出: 总数: 10个对象

# 不支持表达式，需先计算再打印
$sum = 1 + 2
PRINT $sum
```

#### ALERT - 外部推送

```ecs
# 发送推送通知（引号可选，变量用 & 连接）
ALERT 操作完成！
ALERT 已刷 & $count & 次闪光
ALERT 你好 & $1
```

### 1.3 等待延时

```ecs
# 使用 WAIT 关键字
WAIT 100         # 延时100ms
WAIT $duration   # 使用变量

# 直接写数字也等效于 WAIT
500              # 等效于 WAIT 500

# 无参数调用默认50ms
WAIT             # 延时50ms
```

---

## 第二部分：按键与摇杆

### 2.1 基本按键

```ecs
# 按键操作（默认延时50ms）
A              # 按A键
B              # 按B键
X              # 按X键
Y              # 按Y键
L              # 按L键
R              # 按R键
ZL             # 按ZL键
ZR             # 按ZR键
HOME           # 按HOME键
CAPTURE        # 按截屏键
PLUS           # 按+键
MINUS          # 按-键
LCLICK         # 按下左摇杆
RCLICK         # 按下右摇杆

# 指定延时（毫秒）
A 100          # 按A键100ms
B 200          # 按B键200ms

# 使用变量控制延时
$delay = 150
A $delay       # 按A键$delay毫秒
```

### 2.2 按键状态控制

```ecs
# 按住按键（需要手动松开）
HOME DOWN      # 按住HOME键
# 保持按住状态...
HOME UP        # 松开HOME键
```

### 2.3 摇杆方向

```ecs
# 左右摇杆 - 方向控制
LS UP          # 左摇杆向上推
LS DOWN        # 左摇杆向下推
LS LEFT        # 左摇杆向左推
LS RIGHT       # 左摇杆向右推

RS UP          # 右摇杆向上推
RS DOWN        # 右摇杆向下推
RS LEFT        # 右摇杆向左推
RS RIGHT       # 右摇杆向右推

# 对角方向
LS UPLEFT      # 左摇杆左上
LS UPRIGHT     # 左摇杆右上
LS DOWNLEFT    # 左摇杆左下
LS DOWNRIGHT   # 左摇杆右下

# 重置摇杆（回中）
LS RESET       # 左摇杆回中
RS RESET       # 右摇杆回中
```

### 2.4 摇杆角度

```ecs
# 角度控制（0-360度）
LS 0           # 左摇杆向右（0度）
LS 45          # 左摇杆右上方（45度）
LS 90          # 左摇杆向上（90度）
LS 180         # 左摇杆向左（180度）
LS 270         # 左摇杆向下（270度）

RS 45          # 右摇杆45度角
RS 90          # 右摇杆90度角
```

### 2.5 摇杆时序

```ecs
# 摇杆推到指定方向，延时后自动回中
LS UP,100      # 左摇杆向上推100ms后回中
RS 45,200      # 右摇杆45度角200ms后回中
LS DOWN,$dur   # 使用变量控制延时

# 手动控制摇杆状态
LS UP          # 推左摇杆向上
WAIT 1000      # 保持1秒
LS RESET       # 手动回中
```

---

## 第三部分：流程控制

### 3.1 条件语句 (IF)

#### 基本语法

```ecs
# 简单条件
IF $a > 0
    PRINT "正数"
ENDIF
```

#### IF-ELSE 结构

```ecs
IF $a > 0
    PRINT "正数"
ELSE
    PRINT "负数或零"
ENDIF
```

#### IF-ELIF-ELSE 结构

```ecs
IF $score >= 90
    PRINT "优秀"
ELIF $score >= 80
    PRINT "良好"
ELIF $score >= 60
    PRINT "及格"
ELSE
    PRINT "不及格"
ENDIF
```

#### 嵌套条件

```ecs
IF $a > 0
    IF $a < 100
        PRINT "a在0-100之间"
    ELSE
        PRINT "a大于等于100"
    ENDIF
ELSE
    PRINT "a小于等于0"
ENDIF
```

### 3.2 FOR 循环

#### 计次循环

```ecs
# 重复执行指定次数
FOR 10
    A
    WAIT 100
NEXT
```

#### 变量计次循环

```ecs
$count = 5
FOR $count
    PRINT "循环"
    WAIT 100
NEXT
```

#### 范围循环

```ecs
# 指定变量和范围
FOR $i = 1 TO 10
    PRINT $i
NEXT

# 从0开始
FOR $i = 0 TO 100
    PRINT $i
NEXT
```

#### 无限循环

```ecs
FOR
    # 循环体
    IF $condition
        BREAK      # 跳出循环
    ENDIF
    WAIT 100
NEXT
```

### 3.3 WHILE 循环

先判断条件，条件为真时执行循环体。

```ecs
$count = 0
WHILE $count < 10
    PRINT $count
    $count += 1
END
```

```ecs
# 等待条件满足
$match = 0
WHILE $match < 90
    $match = @准备就绪
    WAIT 500
END
```

### 3.4 UNTIL 循环

先执行循环体，再判断条件，条件为真时继续循环。

```ecs
$count = 0
UNTIL $count >= 10
    PRINT $count
    $count += 1
END
```

```ecs
# 至少执行一次
$found = @目标图像
UNTIL $found > 90
    A
    WAIT 100
    $found = @目标图像
END
```

### 3.5 循环控制

#### BREAK - 跳出循环

```ecs
# 跳出当前循环
FOR 100
    IF $stop
        BREAK
    ENDIF
NEXT

# 跳出多层循环（指定层数，最大3层）
FOR $i = 1 TO 10
    FOR $j = 1 TO 10
        IF $emergency
            BREAK 2    # 跳出2层循环
        ENDIF
    NEXT
NEXT
```

#### CONTINUE - 跳过本次循环

```ecs
FOR $i = 1 TO 10
    IF $i == 5
        CONTINUE    # 跳过第5次
    ENDIF
    PRINT "当前: " & $i
NEXT
```

### 3.6 循环嵌套示例

```ecs
# 双层循环
FOR $i = 1 TO 3
    FOR $j = 1 TO 3
        PRINT "i=" & $i & ", j=" & $j
    NEXT
NEXT

# 条件跳出嵌套循环
FOR $i = 1 TO 10
    FOR $j = 1 TO 10
        $found = @目标图像
        IF $found > 90
            BREAK 2
        ENDIF
    NEXT
NEXT
```

---

## 第四部分：图像识别

### 4.1 基础语法

`@` 标签语法用于图像识别，需要在脚本的 `imglabel` 目录下存在对应文件名的 IL 标签文件。标签的制作和配置请参考搜图控制台。

```ecs
# 图像识别语法：@标签名称
$result = @目标图像

# 获取匹配度（0-100整数）
$confidence = @闪光特征
PRINT "匹配度: " & $confidence
```

### 4.2 在条件中使用

```ecs
# 根据图像识别结果做判断
IF @目标图像 > 90
    PRINT "找到目标！"
    A
    WAIT 100
ELSE
    PRINT "未找到目标"
ENDIF
```

### 4.3 匹配度含义

- **90-100**: 高度匹配，可以确认
- **80-89**: 较好匹配，通常可用
- **70-79**: 一般匹配，需要验证
- **< 70**: 匹配度较低，可能不准确

### 4.4 等待图像出现

```ecs
# 等待特定图像出现，最多等待30秒
$max_attempts = 30
FOR $i = 1 TO $max_attempts
    $match = @对话框确认
    IF $match > 90
        PRINT "对话框出现"
        BREAK
    ENDIF
    WAIT 1000
NEXT
```

### 4.5 循环检测

```ecs
# 循环检测闪光宝可梦
FOR 1000
    $shiny = @闪光特征
    IF $shiny > 95
        ALERT "发现闪光！"
        PRINT "闪光匹配度: " & $shiny
        BREAK
    ENDIF

    # 执行操作以继续寻找
    A
    WAIT 2000
NEXT
```

### 4.6 多阶段识别

```ecs
# 粗略定位 + 精确识别
IF @大范围特征 > 75
    PRINT "可能找到目标区域"
    WAIT 500     # 等待画面稳定

    # 在区域内精确识别
    IF @精确特征 > 90
        PRINT "确认找到目标"
        A
        WAIT 100
    ELSE
        PRINT "特征不匹配，继续寻找"
    ENDIF
ELSE
    PRINT "未找到目标区域"
ENDIF
```

### 4.7 视觉库函数

当图像识别可用时，以下函数自动可用：

```ecs
# FRAME - 截取屏幕
$img = FRAME()                    # 截取全屏
$img = FRAME($x, $y, $w, $h)     # 截取指定区域

# OCR - 文字识别
$text = OCR($x, $y, $w, $h)              # 默认中文识别
$text = OCR($x, $y, $w, $h, $lang)      # 指定语言

# ROI - 区域提取
$cropped = ROI($img, $x, $y, $w, $h)
```

---

## 第五部分：变量与数据类型

### 5.1 变量

以 `$` 开头，可重新赋值。变量名支持中文字符。

```ecs
$a = 1
$test = 233
$真 = 2 > 1       # 布尔值 true
$count = 0
$name = "伊机控"

# 中文变量名
$生命值 = 100
$攻击力 = 50
$名字 = "勇者"
```

### 5.2 常量与弃赋值

以 `_` 开头（不带 `$`）的标识符是**常量**：声明时必须赋值，且右侧须为编译期可求值的表达式（字面量、其他常量及其算术组合），求值结果折叠进使用点；同名常量重复定义报错。常量在编译期固定，不占运行时存储。同一常量在函数外声明即为模块级常量，库文件中的常量对本模块可见（跨模块不导出）。

```ecs
_MAX_HP = 100
_NAME = "勇者"
_RATIO = 1.5
_ENABLED = true

# 输出 100
PRINT _MAX_HP
_MAX_HP = 200          # 错误：常量重复定义
```

`_ = 表达式` 是**弃赋值**：求值右侧表达式但丢弃结果（用于显式消费有副作用的调用）。

```ecs
_ = RAND(10)           # 消耗一个随机数，不保存
```

### 5.3 数据类型

#### 整数 (INT)

默认32位有符号整数，范围：-2,147,483,648 到 2,147,483,647

```ecs
$number = 42
$negative = -10
$zero = 0
```

#### 布尔值 (BOOL)

布尔字面量仅支持全小写的 `true`/`false`（`TRUE`/`True` 等写法报错）；布尔值也可由比较与逻辑表达式产生。

```ecs
$ready = true
$busy = false
$is_ready = 1 > 0     # true
$isValid = 1 > 2      # false
$flag = 5 == 5        # true
$ok = true and not $busy   # 逻辑运算
```

#### 字符串 (STRING)

支持双引号和单引号，支持转义字符。

```ecs
$str1 = "内容1"
$str2 = 'abc'
$empty = ""

# 转义字符
$newline = "第一行\n第二行"
$tab = "列1\t列2"
$quote = "他说\"你好\""
$backslash = "路径\\到\\文件"
```

#### 数组

支持同类型数组，使用方括号定义。**初始化元素仅允许编译期常量**（数字、字符串、`true`/`false`、`_` 常量及其一元负号）；变量、函数调用与识图标签在语法阶段即被拒绝。需要运行时构造的数组用 `APPEND` 逐个添加。

```ecs
$numbers = [1, 2, 3, 4, 5]
$empty = []
$names = ["Alice", "Bob", "Charlie"]
$table = [1, -2, _MAX_HP]
$bad = [$x]            # 错误：数组初始化只允许常量元素
$good = APPEND([], $x) # 运行时构造用 APPEND
```

---

## 第六部分：运算符

### 6.1 算术运算符

```ecs
$result = 10 + 5      # 加法: 15
$result = 10 - 3      # 减法: 7
$result = 6 * 7       # 乘法: 42
$result = 20 / 4      # 除法: 5（浮点结果）
$result = 20 \ 3      # 整除: 6（向下取整）
$result = 10 % 3      # 取余: 1
```

### 6.2 位运算符

```ecs
$result = $a & $b     # 按位与
$result = $a | $b     # 按位或
$result = $a ^ $b     # 按位异或
$result = ~$a         # 按位取反
$result = $a << 2     # 左移
$result = $a >> 2     # 右移
```

### 6.3 比较运算符

```ecs
$a > $b       # 大于
$a >= $b      # 大于等于
$a < $b       # 小于
$a <= $b      # 小于等于
$a == $b      # 等于
$a != $b      # 不等于
```

### 6.4 逻辑运算符

注意：逻辑运算符必须全小写。

```ecs
$result = $a and $b    # 逻辑与
$result = $a or $b     # 逻辑或
$result = not $a       # 逻辑非

# 复杂条件
IF ($score >= 60) and ($attendance >= 80)
    PRINT "合格"
ENDIF
```

### 6.5 字符串运算符

```ecs
# 字符串连接（& 或 +）
$msg = "Hello" & " " & "World"
$msg2 = "Hello" + " " + "World"

# 字符串包含检测（in）
$hasKeyword = "error" in $errorMessage    # 返回 bool
$isSubstr = "abc" in "abcdef"             # true
```

### 6.6 数组运算符

```ecs
# 数组包含检测（in）
$found = 3 in $numbers         # 检查3是否在数组中
```

### 6.7 赋值运算符

```ecs
$a = 10        # 基本赋值
$a += 5        # 加法赋值: $a = $a + 5
$a -= 3        # 减法赋值: $a = $a - 3
$a *= 2        # 乘法赋值: $a = $a * 2
$a /= 4        # 除法赋值: $a = $a / 4
$a \= 3        # 整除赋值: $a = $a \ 3
$a %= 3        # 取余赋值: $a = $a % 3
$a &= 0xFF     # 按位与赋值
$a |= 0x01     # 按位或赋值
$a ^= 0x02     # 按位异或赋值
$a <<= 2       # 左移赋值
$a >>= 1       # 右移赋值
```

### 6.8 运算符优先级

从高到低：

| 优先级 | 运算符 | 说明 |
|--------|--------|------|
| 6 | `-` `~` `not` | 一元运算符（取反、位取反、逻辑非） |
| 5 | `*` `/` `\` `%` `&` `<<` `>>` | 乘除、位运算 |
| 4 | `+` `-` `\|` `^` | 加减、位运算 |
| 3 | `==` `!=` `<` `<=` `>` `>=` `in` | 比较运算 |
| 2 | `and` | 逻辑与 |
| 1 | `or` | 逻辑或 |

---

## 第七部分：函数

### 7.1 函数定义

函数参数不再限制为 7 个。参数数受字节码上限（最多 254 个）和**单个函数的 255 槽寄存器预算**
共同约束：参数、调用暂存、存活值和表达式临时值均占槽位，预算不足时会报寄存器溢出。普通函数与
`EXTERN FUNC` 使用相同的调用规则；GUI 与 CLI 均可调用超过 7 个参数的函数。

#### 无参数函数

```ecs
FUNC say_hello
    PRINT "Hello!"
ENDFUNC
```

#### 有参数函数

```ecs
FUNC greet($name)
    PRINT "Hello, " & $name
ENDFUNC
```

参数类型标注是可选的，类型为 `INT` 时可省略。

#### 带类型标注的函数

```ecs
# INT 类型省略标注
FUNC add($a, $b):INT
    RETURN $a + $b
ENDFUNC

# 非 INT 类型需要标注
FUNC greet($name:STRING)
    PRINT "Hello, " & $name
ENDFUNC

FUNC is_positive($number):BOOL
    RETURN $number > 0
ENDFUNC

# 调用
$flag = is_positive(5)   # true (1 > 0)
$flag2 = is_positive(-1) # false (1 > 2)
```

#### 空参数列表

```ecs
FUNC sayHello()
    PRINT "Hello!"
ENDFUNC

FUNC getRandom():INT
    RETURN RAND(100)
ENDFUNC
```

### 7.2 函数调用

独立调用不带括号，例如 `BEEP 440, 100`。只有表达式中的调用带括号，例如 `$r = RAND(10)` 或 `WAIT RAND(100) + 50`。省略全部实参的自定义函数用 `CALL 函数名`。`PRINT`、`ALERT` 使用第 1.2 节的文本分段规则。

```ecs
# 调用无返回值函数 - CALL 语法
CALL say_hello

# 调用有参数函数 - 语句式调用
greet "World"
greet $name

# 调用有返回值函数 - 表达式式调用
$result = add(10, 20)
PRINT "结果: " & $result

# 返回布尔值
FUNC isPositive($n):BOOL
    RETURN $n > 0
ENDFUNC

$flag = isPositive(5)   # true (1 > 0)
```

### 7.3 函数特性

#### 默认参数

```ecs
FUNC repeatDelay($times: INT, $ms: INT = 50)
    FOR $times
        WAIT $ms
    NEXT
ENDFUNC

repeatDelay 3          # 每次 50 ms
repeatDelay 3, 100    # 每次 100 ms
```

- 默认参数放在必填参数之后，只能从末尾省略。没有类型标注时，参数类型为 `INT`。
- 默认值可用 `INT`、`DOUBLE`、`BOOL` 和 `STRING` 字面量，包括负数、`true`、`false` 和空字符串。`DOUBLE` 也接受整数字面量。变量、命名常量、运算和调用不能用作默认值。
- 编译器在调用处补齐实参。重载匹配程度相同时，优先选择需要补齐参数较少的重载；仍有多个候选时报告歧义。

#### 递归与重载

```ecs
# 递归函数
FUNC factorial($n):INT
    IF $n <= 1
        RETURN 1
    ENDIF
    RETURN $n * factorial($n - 1)
ENDFUNC

# 函数重载（按参数数量区分）
FUNC log($msg)
    PRINT $msg
ENDFUNC

FUNC log($msg, $level)
    PRINT "[" & $level & "] " & $msg
ENDFUNC
```

### 7.4 返回值

```ecs
# 有返回值函数必须在所有路径都有 RETURN
FUNC max($a, $b):INT
    IF $a > $b
        RETURN $a
    ELSE
        RETURN $b
    ENDIF
ENDFUNC

# void 函数可以省略 RETURN
FUNC printInfo($name)
    PRINT "Name: " & $name
    # 自动结束
ENDFUNC
```

---

## 第八部分：结构体

### 8.1 结构体定义

使用 `STRUCT` 关键字定义结构体，`END` 结束。

```ecs
STRUCT Point
    $x:INT
    $y:INT
END

STRUCT Player
    $name:STRING
    $hp:INT
    $mp:INT
    $level:INT
END
```

### 8.2 结构体字段类型

```ecs
STRUCT Config
    $width:INT
    $height:INT
    $title:STRING
    $enabled:BOOL
    $data:BYTE[10]      # 固定长度数组字段
END
```

### 8.3 结构体实例化

```ecs
# 创建结构体实例
$p = Point{}
$player = Player{}

# 访问和赋值字段
$p.x = 100
$p.y = 200
$player.name = "勇者"
$player.hp = 100
```

### 8.4 结构体字段访问

```ecs
# 读取字段
PRINT $p.x
PRINT $player.name

# 链式访问
STRUCT Rect
    $origin:Point
    $size:Point
END

$rect = Rect{}
$rect.origin.x = 10
$rect.origin.y = 20

# 在表达式中使用
$sum = $p.x + $p.y
```

### 8.5 内置结构体 Pixel

```ecs
# Pixel 结构体预定义，包含 R, G, B, A 四个 INT 字段
$pixel = Pixel{}
$pixel.R = 255
$pixel.G = 128
$pixel.B = 0
$pixel.A = 255
```

---

## 第九部分：数组与切片

### 9.1 数组操作

```ecs
# 创建数组
$numbers = [1, 2, 3, 4, 5]

# 访问元素（从0开始）
$first = $numbers[0]
$third = $numbers[2]

# 修改元素
$numbers[0] = 10

# 数组长度
$len = LEN($numbers)    # 5

# 添加元素（返回新数组）
$numbers = APPEND($numbers, 6)
```

### 9.2 切片操作

```ecs
$arr = [10, 20, 30, 40, 50]

# 获取切片 [start:end]
$Slice = $arr[1:4]      # [20, 30, 40]

# 省略 start（从头开始）
$first3 = $arr[:3]      # [10, 20, 30]

# 省略 end（到末尾）
$last2 = $arr[3:]       # [40, 50]

# 字符串也支持切片
$str = "Hello World"
$sub = $str[0:5]        # "Hello"
```

### 9.3 数组包含检测

```ecs
$arr = [1, 2, 3, 4, 5]
$has3 = 3 in $arr       # true
$has9 = 9 in $arr       # false
```

---

## 第十部分：内置函数

### 10.1 系统函数

```ecs
WAIT 50               # 延时50ms（默认50ms）
$t = TIME()           # 获取运行时间（毫秒）
$r = RAND(100)        # 随机数0-99
BEEP 1000, 200        # 蜂鸣器：频率1kHz，持续200ms（Windows）
$dir = ENV("PATH")    # 获取环境变量
```

### 10.2 集合操作函数

```ecs
# APPEND - 数组添加元素（返回新数组）
$numbers = [1, 2, 3]
$numbers = APPEND($numbers, 4)   # [1, 2, 3, 4]

# LEN - 获取数组或字符串长度
$count = LEN($numbers)           # 4
$strlen = LEN("Hello")           # 5
```

### 10.3 类型转换函数

```ecs
# STRING - 转换为字符串
$str = STRING(42)                # "42"
$str = STRING(true)              # "true"
$str = STRING(3.14)              # "3.14"

# INT - 转换为整数：数值截断取整；数字字符串直接解析
$num = INT(3.14)                 # 3
$num = INT("123")                # 123
$num = INT("  -45 ")             # -45（支持前后空白与正负号）
# 无法解析的字符串（如 "12a"、空串）返回 0；
# 布尔值传参建议先存入 BOOL 变量再使用。
```

### 10.4 字符串编码函数

```ecs
# ENCODE - 将字节数组编码为字符串
$bytes = [72, 101, 108, 108, 111]
$str = ENCODE($bytes)            # "Hello"
$str = ENCODE($bytes, "utf8")    # 指定编码
```

### 10.5 JSON 查询函数

```ecs
# JQ - JSON 数据查询
$json = '{"name": "test", "value": 42}'
$name = JQ($json, ".name")       # "test"
$value = JQ($json, ".value")     # 42
```

### 10.6 Amiibo 函数

```ecs
# AMIIBO - 切换 Amiibo 槽位（ESP32专属）
AMIIBO 0             # 切换到槽位0
AMIIBO 5             # 切换到槽位5
AMIIBO $slot         # 使用变量

# REBOOT - 请求重启设备（当前静默跳过）
REBOOT
```

---

## 第十一部分：模块与导入

### 11.1 导入规则

模块可见性由目录结构决定（目录即包，类 Go）：

- **主脚本并列互不打扰**：项目根可并列任意多个主脚本，各自独立编译运行；
  主脚本只默认导入 std/vision/lib，不与同目录其他脚本互见。
- **模块同目录互相可见**：同一目录内的模块互见函数/结构体/常量，无需 IMPORT；扫描不递归，
  lib/ 的各级子目录各自适用该规则。
- **lib/ 目录自动导入**：主脚本同目录 `lib/*.ecs` 自动对主脚本可见（lib 内文件互见同上）；
  显式 `IMPORT` 与自动导入重复时以显式导入为准：有 `AS` 用别名限定访问，无 `AS` 与隐式导入无异。
- **lib/ 子目录必须显式导入**：导入路径相对**项目 lib/ 目录**解析，只允许相对路径；
  lib/ 之外的脚本不可导入。

完整规则与编译序见 [ModuleImportRules.md](ModuleImportRules.md)；脚手架可通过
`ezcon init` 生成（见 §11.4）。

```ecs
# 显式导入（lib/ 子目录必须；须放在脚本开头；路径相对 lib/）
IMPORT "net/http.ecs"          # → lib/net/http.ecs，模块名 "lib/net/http"
IMPORT "tools.ecs" AS t        # lib/tools.ecs（顶层已自动导入；重复导入以显式为准）；AS 别名：只能 t.func() 限定访问

# 同目录 / lib/ 内的函数直接调用，无需 IMPORT
$r = twice(21)
```

### 11.2 库脚本规范

库脚本（被他人调用的模块）只能包含：
- 函数定义（FUNC/ENDFUNC）
- 结构体定义（STRUCT/END）
- 外部函数声明（EXTERN）
- 全局变量或常量定义（模块私有，调用方不可见；顶层语句编译为模块初始化，先于 main 执行）

```ecs
# lib/math.ecs
FUNC max($a, $b):INT
    IF $a > $b
        RETURN $a
    ELSE
        RETURN $b
    ENDIF
ENDFUNC

FUNC min($a, $b):INT
    IF $a < $b
        RETURN $a
    ELSE
        RETURN $b
    ENDIF
ENDFUNC
```

### 11.3 标准库

标准库源码位于仓库根目录的 [lib/std.ecs](../lib/std.ecs) 和 [lib/vision.ecs](../lib/vision.ecs)。构建时两份文本嵌入程序集，运行时自动可用，无需在脚本项目中复制或导入：

```ecs
$text = READFILE("config.json")  # std
$frame = FRAME()                 # vision
```

### 11.4 项目初始化（ezcon init）

CLI 提供脚手架命令，默认在当前目录生成基础项目框架：

```bash
ezcon init [path] [--force]
```

生成结构：

```
<项目根>/
├── main.ecs          主脚本（调用 lib/ 中的 ADD 并打印欢迎信息）
├── lib/mod1.ecs      库模块（FUNC ADD）
├── models/           模型/字典资产（空）
└── ImgLabel/         识图标签（空；运行时只识别顶层 *.IL）
```

- `path` 缺省为当前目录，目录不存在时自动创建
- 已存在 `main.ecs` / `lib/mod1.ecs` 时默认拒绝且不做任何写入；`--force` 只覆盖这两个模板文件
- `lib/*.ecs` 自动导入（规则 R3），`main.ecs` 无需 `IMPORT`
- `models/` 只是脚本相对路径约定（如 `NET_LOAD("models/x.onnx")`），运行前需在项目根目录执行
  `ezcon run main.ecs`

---

## 第十二部分：FFI 外部函数

### 12.1 声明外部函数

使用 `EXTERN FUNC` 声明 DLL 中的原生函数：

```ecs
# 基本语法
EXTERN FUNC Sleep($ms:INT) FROM "kernel32.dll"
EXTERN FUNC GetForegroundWindow():PTR FROM "user32.dll"
```

### 12.2 支持的类型

| ECS 类型 | 说明 |
|----------|------|
| INT | 32位整数 |
| BOOL | 布尔值 |
| STRING | 字符串（默认 UTF-8 编码） |
| DOUBLE | 双精度浮点 |
| PTR | 原生指针 |

### 12.3 使用示例

```ecs
# 声明
EXTERN FUNC Sleep($ms:INT) FROM "kernel32.dll"
EXTERN FUNC GetForegroundWindow():PTR FROM "user32.dll"
EXTERN FUNC MessageBoxW($hwnd:PTR, $text:STRING, $caption:STRING, $flags:INT):INT FROM "user32.dll"
EXTERN FUNC sqrt($x:DOUBLE):DOUBLE FROM "msvcrt.dll"

# 调用（与普通函数一致）
Sleep 1000
$hwnd = GetForegroundWindow()
MessageBoxW $hwnd, "Hello", "Title", 0
$x = sqrt(2.0)
```

### 12.4 指定导出名称

```ecs
# 使用 AS 指定实际导出函数名
EXTERN FUNC mySleep($ms:INT) AS "Sleep" FROM "kernel32.dll"
mySleep 1000
```

**注意：** 调用原生函数存在崩溃风险，请确保参数类型和数量正确。

---

## 第十三部分：高级特性

### 13.1 表达式中的函数调用

```ecs
# 函数调用可以作为表达式使用
$result = add(1, 2)
PRINT $result

# 嵌套函数调用
$result = add(multiply(2, 3), 1)

# 在条件中使用
IF isReady()
    PRINT "Ready"
ENDIF
```

### 13.2 括号表达式

```ecs
# 使用括号控制运算优先级
$result = (1 + 2) * 3    # 9
$flag = ($a > 0) and ($b < 100)
```

### 13.3 字符串切片

```ecs
$str = "Hello World"
$sub1 = $str[0:5]       # "Hello"
$sub2 = $str[6:]        # "World"
$sub3 = $str[:5]        # "Hello"
```

---

## 第十四部分：实用示例

### 14.1 基础自动化

```ecs
# 基础按键和延时
A
WAIT 100
B
WAIT 100
```

### 14.2 智能脚本

```ecs
# 根据条件执行不同操作
$is_ready = @准备就绪
IF $is_ready > 80
    A
    WAIT 100
ELSE
    B
    WAIT 200
ENDIF
```

### 14.3 循环操作

```ecs
# 重复执行操作
FOR 10
    A
    WAIT 50
NEXT

# 条件循环
$counter = 0
WHILE $counter < 100
    $match = @目标图像
    IF $match > 90
        PRINT "找到目标"
        BREAK
    ENDIF
    $counter += 1
    WAIT 500
END
```

### 14.4 综合应用：自动刷闪光

```ecs
# 定义辅助函数
FUNC check_shiny():BOOL
    $match = @闪光特征
    RETURN $match > 95
ENDFUNC

FUNC safe_press($key, $delay)
    $key
    WAIT $delay
ENDFUNC

# 主循环
$found = 1 > 2
FOR 1000
    # 遇到宝可梦
    A
    WAIT 2000

    # 检查是否闪光
    IF check_shiny()
        ALERT "发现闪光！"
        $found = 1 > 0
        BREAK
    ENDIF

    # 重置
    HOME
    WAIT 1000
NEXT

IF $found
    ALERT "脚本完成：找到闪光！"
ELSE
    ALERT "脚本完成：未找到闪光"
ENDIF
```

### 14.5 使用结构体管理状态

```ecs
STRUCT GameState
    $phase:INT
    $attempt:INT
    $found:BOOL
END

$state = GameState{}
$state.phase = 0
$state.attempt = 0
$state.found = 1 > 2

WHILE not $state.found
    IF $state.phase == 0
        # 阶段0：准备
        PRINT "准备中..."
        $state.phase = 1
    ELIF $state.phase == 1
        # 阶段1：搜索
        $match = @目标
        IF $match > 90
            $state.found = 1 > 0
        ENDIF
        $state.attempt += 1
    END

    IF $state.attempt >= 100
        BREAK
    ENDIF
    WAIT 500
END
```

### 14.6 库文件使用示例

```ecs
# 主脚本
IMPORT "math.ecs"
IMPORT "utils.ecs"

$a = 10
$b = 20
$max = max($a, $b)
PRINT "最大值: " & $max
```

```ecs
# lib/math.ecs
FUNC add($a, $b):INT
    RETURN $a + $b
ENDFUNC

FUNC multiply($a, $b):INT
    RETURN $a * $b
ENDFUNC
```

---

## ONNX 句柄族（NET_IMAGE / NET_RUNH / NET_SCALE / NET_FREE / NET_UNLOAD）

> 与 NET_* 同族（L3 名表 + VISION 特征位，单片机拒跑）。大数组驻留宿主侧，
> 脚本只见句柄——原生边界纯标量协议不变。适合卷积类视觉模型（det/rec/分类器）。

```ecs
# 图像 → 张量句柄（抓当前画面；负坐标 = 全帧，正坐标 = ROI）
$img = NET_IMAGE(-1, -1, -1, -1, 640, 640, "rgb")    # RGB [1,3,640,640]，像素 0-255
$img = NET_IMAGE(100, 50, 200, 80, 320, 32)          # 灰度 [1,1,32,320]（缺省 mode）

# 逐元素变换 t2 = t·scale + offset（归一化在此组合，如 1/255）
$t = NET_SCALE($img, 0.003921568627, 0.0)

# 以句柄张量为输入推理：返回输出元素个数（0 = 失败）；NET_OUT(i) 逐元素读取
$n = NET_RUNH($net, $t)
$o = NET_OUT(0)

# 释放资源（长脚本建议显式释放张量；会话结束宿主统一回收）
NET_FREE $img
NET_UNLOAD $net
```

约定：
- `NET_IMAGE` 模式串：`"gray"`（[1,1,H,W]）| `"rgb"`（[1,3,H,W]，CHW 平铺）|
  `"letter"`（YOLO letterbox：等比缩放至目标内、居中、四周垫 114 灰、RGB 通道）；
  `"rgb"`/`"gray"` 可加 `'c'` 后缀（如 `"rgbc"`）改为 cover 缩放 + 居中裁剪
  （不变形不垫边，分类模型常规）。`NET_IMAGE_FILE(path, w, h [, mode])` 同管线吃本地图片文件。
- 像素为 0-255 原始值，模型专属归一化用 `NET_SCALE`（全局仿射）与
  `NET_NORM`（逐通道 (x-mean[c])/std[c]，通道号按张量形状自动推断）组合；宿主保持模型中立。
- 张量形状由宿主按模式自动声明，`NET_RUNH` 校验会话与句柄有效性。

---

## 分类链路配方（NET_NORM + NET_ARGMAX + NET_LABEL）

> ResNet 类图像分类模型全链路——预处理策略全部留在脚本可见的 ECS 层
> （`NET_SCALE` ⊕ `NET_NORM` 任意组合），解码用已修二维的 `NET_ARGMAX`，类名走标签表。

```ecs
$net = NET_LOAD("resnet18.onnx")

# 预处理：cover 裁剪 → /255 → ImageNet 逐通道归一化（每步都是通用原语，可自由替换）
$t = NET_SCALE(NET_IMAGE_FILE("test.png", 224, 224, "rgbc"), 1.0 / 255, 0)
$t = NET_NORM($t, [0.485, 0.456, 0.406], [0.229, 0.224, 0.225])

# 推理 + 解码：[1,1000] 向量输出按 1 行 1000 列解码
NET_RUNH $net, $t
$cls = NET_ARGMAX(0)

# 类名（可选辅助层：不加载标签表就零依赖）
NET_LABELS "imagenet_classes.txt"
$label = NET_LABEL($cls)
PRINT $label
```

约定：
- `NET_NORM(tensor, mean, std): PTR` 返回新句柄；mean/std 长度须为 1 或等于通道数，否则 -1。
- `NET_ARGMAX` **末维 = 类别维**：`[1,T,C]` 逐行（PP-OCR rec/序列解码）、
  `[1,N]` 向量输出按 1 行 N 列（分类 logits）。`NET_ROWS()` 同口径。
- `NET_LABELS(path): INT`（**行号即索引**：逐行原样占位，空行/空白字符行也是条目，
  仅去行尾 CR——保 PP-OCR 类字典的行号语义；重复加载整体替换，失败 -1）、
  `NET_LABEL(i): STRING`（越界/未加载 → ""）。纯字符串处理，不依赖推理能力。
  CTC 字典配合：class id c → `NET_LABEL(c - 1)`（blank 占位）。
- top-k / 概率序列等自定义解码：`NET_OUT(i)` 循环自写（预处理与解码均可替换的出口）。

---

## YOLO26 检测配方（YOLO_DETECT + YOLO_* 访问器）

> std 配方 + 宿主加速洞（与 PP-OCR 的 CTC_FOLD 同一模式）。面向 **YOLO26 端到端导出**
> （Ultralytics 默认导出即端到端，免 NMS）：输出 `[1,300,6]` =
> `[x1, y1, x2, y2, conf, class_id]`，坐标在 640×640 letterbox 空间，按分数降序。

```ecs
$net = NET_LOAD("models/yolo26n.onnx")
$c = YOLO_DETECT($net, 100, 80, 400, 300, 0.5)   # 采集 ROI → letterbox → 1/255 → 推理 → 解码
$i = 0
WHILE $i < YOLO_COUNT()
    $cls = YOLO_CLS($i)
    $s = YOLO_SCORE($i)
    $x = YOLO_X1($i)
    PRINT $cls
    $i = $i + 1
END
NET_UNLOAD $net
```

约定：
- `YOLO_DETECT(net, x, y, w, h, thresh): INT` 返回命中数；访问器按**命中列表**下标读取，
  坐标已逆映射回屏幕并**裁剪回 ROI 内容区**（Ultralytics predict 同约定，可直接用于点击/绘制；
  letterbox 几何由配方计算，与宿主 `"letter"` 模式同式零漂移）。
- 防呆在配方层：输出元素数 / `NET_ROWS()` ≠ 6（如 `end2end=False` 导出的 `[1,8400,·]`）→ 返回 -1
  （宿主不做形状假设，协议知识归配方）。
- 越界语义：`YOLO_CLS`/坐标访问器返回 -1，`YOLO_SCORE` 返回 -1.0（与 NET_ARGMAX 同约定）。
- 类别名映射（class_id → 名称）属用户脚本策略（COCO 或自训模型的类别表脚本自理）。
- 想自实现解码策略：`NET_ROWS` + `NET_OUT(i*6+j)` 扁平寻址原始输出。
- 真模型 smoke（OpenCV DNN × YOLO26n 端到端图已验证兼容，见 test/assets/README.md 资产约定）。

---

## ONNX 推理函数（NET_*）

> 走 L3 名表，宿主须装配 `IInference` 能力（OpenCvSharp.Dnn 后端）；
> 镜像带 VISION 特征位——单片机参考桩不支持，加载期拒跑（ECS_ERR_FEAT）。

```ecs
# 加载 ONNX 模型，返回会话句柄（-1 = 失败）
$net = NET_LOAD("models/demo.onnx")

# 句柄族：图像/张量大数组驻留宿主，脚本只见句柄
$img = NET_IMAGE(0, 0, 0, 0, 64, 32, "rgb")   # 采集 → 张量句柄
$t = NET_SCALE($img, 1.0 / 255, -0.25)        # 仿射变换（如 PP-OCR 归一化）
$n = NET_RUNH($net, $t)                       # 推理，返回输出元素个数（0 = 失败）

# 逐元素读取输出（越界返回 0）
$o0 = NET_OUT(0)
PRINT $o0
```

约束：
- 纯标量协议——原生调用边界不携带数组，大数组驻留宿主（张量/输出经句柄引用），输出经 `NET_OUT(i)` 逐个读取。
- 未装配推理能力时按 S-21 缺省值表降级（不报错）：`NET_LOAD` 返回 -1、`NET_ARGMAX` 返回 -1、句柄族（`__NET_IMAGE__`/`__NET_IMAGE_FILE__`/`NET_RUNH`/`NET_SCALE`/`NET_NORM`/`NET_ROWS`/`NET_FREE`/`NET_UNLOAD`）返回 0、`NET_OUT` 返回 0；标签表 `NET_LABELS` 返回 -1、`NET_LABEL` 返回 ""；YOLO 侧 `__YOLO_DECODE__`/`YOLO_COUNT` 返回 0、`YOLO_*` 访问器返回 -1/-1.0。
- 模型文件为外部资产，不入库。

---

## 附录

### A. 关键字完整列表

<!-- BEGIN GENERATED: keywords -->
| 类别 | 关键字 |
|------|--------|
| 关键字 | `import` / `if` / `elif` / `else` / `endif` / `while` / `until` / `end` / `for` / `to` / `in` / `step` / `break` / `continue` / `next` / `func` / `endfunc` / `return` / `true` / `false` / `reset` / `extern` / `as` / `from` / `struct` |
| 逻辑词 | `and` / `or` / `not` |
| 按键 | `A` / `B` / `X` / `Y` / `L` / `R` / `ZL` / `ZR` / `MINUS` / `PLUS` / `HOME` / `CAPTURE` / `LCLICK` / `RCLICK` |
| 摇杆 | `LS` / `RS` |
| 方向 | `UP` / `DOWN` / `LEFT` / `RIGHT` / `DOWNLEFT` / `DOWNRIGHT` / `UPLEFT` / `UPRIGHT` |
<!-- END GENERATED: keywords -->

> 表体由 `test/EasyCon.Tests/Docs/ScriptDocSyncTests.cs` 从 `src/EasyCon.Script/Syntax/Lexer.cs` 的词表生成并校验，
> 词名保持源码拼写：通用关键字接受全大写或全小写（`true` / `false` 仅全小写），`and` / `or` / `not` 小写，
> 按键 / 摇杆 / 方向大写。重新生成表体：
>
> ```bash
> EASYCON_REGEN_SCRIPT_DOC=1 dotnet test test/EasyCon.Tests/EasyCon.Tests.csproj -c Release --filter "FullyQualifiedName~ScriptDocSyncTests.Regenerate_DocAppendices"
> ```

### B. 内置函数速查

<!-- BEGIN GENERATED: builtins -->
| 符号 | 参数 | 返回 | 路由 | 特征位 | MCU | 备注 |
|------|------|------|------|--------|-----|------|
| `WAIT` | duration: int = 50 | void | Intrinsic |  | ✓ |  |
| `APPEND` | array: any, value: any | any | Intrinsic |  | ✓ |  |
| `LEN` | var: any | int | Intrinsic |  | ✓ |  |
| `STRING` | var: any | string | Intrinsic |  | ✓ |  |
| `INT` | var: any | int | Intrinsic |  | ✓ |  |
| `__CAPTURE__` | x: int, y: int, width: int, height: int | string | NativeName |  |  |  |
| `__TESSERACT__` | x: int, y: int, width: int, height: int, lang: string | string | NativeName |  |  |  |
| `__ROI__` | image: string, x: int, y: int, width: int, height: int | string | NativeName |  |  |  |
| `__TESSERACT_INIT__` | lang: string, dataPath: string, engineMode: string, psmode: string | bool | NativeName |  |  |  |
| `__CTC_FOLD__` | blank: int, charset: string, base: int | string | NativeName | Vision |  |  |
| `PRINT` | message: string = "" | void | Syscall |  | ✓ |  |
| `ALERT` | message: string | void | Syscall |  | ✓ |  |
| `RAND` | max: int = 100 | int | Syscall |  | ✓ |  |
| `TIME` |  | int | Syscall |  | ✓ |  |
| `BEEP` | freq: int, duration: int | void | Syscall |  | ✓ |  |
| `AMIIBO` | index: int | void | Syscall |  | ✓ |  |
| `ARG` | index: int | string | Syscall |  | ✓ |  |
| `ENV` | name: string | string | Syscall |  | ✓ |  |
| `REBOOT` |  | void | Syscall |  | ✓ |  |
| `APP` |  | string | Syscall |  | ✓ | 运行时值 |
| `OCR_CONF` |  | int | Syscall |  |  |  |
| `FOPEN` | path: string, mode: string | ptr | Syscall | File |  |  |
| `FREAD` | handle: ptr, count: int | string | Syscall | File | ✓ |  |
| `FWRITE` | handle: ptr, data: string | int | Syscall | File | ✓ |  |
| `FCLOSE` | handle: ptr | void | Syscall | File |  |  |
| `FEOF` | handle: ptr | bool | Syscall | File |  |  |
| `FILE_EXISTS` | path: string | bool | Syscall | File |  |  |
| `__ENCODE__` | array: byte[], type: string | string | NativeName |  |  |  |
| `__JQ__` | json: string, query: string | string | NativeName |  |  |  |
| `AUDIO_LOAD` | labelName: string | void | NativeName | Audio |  |  |
| `AUDIO_SCORE` | labelName: string | int | NativeName | Audio |  |  |
| `AUDIO_UNLOAD` | labelName: string | void | NativeName | Audio |  |  |
| `NET_LOAD` | path: string | ptr | NativeName | Vision |  |  |
| `NET_OUT` | index: int | double | NativeName | Vision |  |  |
| `__NET_IMAGE__` | image: string, width: int, height: int, mode: string | ptr | NativeName | Vision |  |  |
| `NET_RUNH` | net: ptr, tensor: ptr | int | NativeName | Vision |  |  |
| `NET_SCALE` | tensor: ptr, scale: double, offset: double | ptr | NativeName | Vision |  |  |
| `NET_FREE` | handle: ptr | int | NativeName | Vision |  |  |
| `NET_UNLOAD` | net: ptr | int | NativeName | Vision |  |  |
| `NET_ARGMAX` | row: int | int | NativeName | Vision |  |  |
| `NET_ROWS` |  | int | NativeName | Vision |  |  |
| `NET_NORM` | tensor: ptr, mean: double[], std: double[] | ptr | NativeName | Vision |  |  |
| `__NET_IMAGE_FILE__` | path: string, width: int, height: int, mode: string | ptr | NativeName | Vision |  |  |
| `NET_LABELS` | path: string | int | NativeName |  |  |  |
| `NET_LABEL` | index: int | string | NativeName |  |  |  |
| `__YOLO_DECODE__` | thresh: double, scale: double, padX: double, padY: double, roiX: int, roiY: int | int | NativeName | Vision |  |  |
| `YOLO_COUNT` |  | int | NativeName | Vision |  |  |
| `YOLO_CLS` | index: int | int | NativeName | Vision |  |  |
| `YOLO_SCORE` | index: int | double | NativeName | Vision |  |  |
| `YOLO_X1` | index: int | int | NativeName | Vision |  |  |
| `YOLO_Y1` | index: int | int | NativeName | Vision |  |  |
| `YOLO_X2` | index: int | int | NativeName | Vision |  |  |
| `YOLO_Y2` | index: int | int | NativeName | Vision |  |  |
| `__DET_BOXES__` | thresh: double, scale: double, roiX: int, roiY: int, mapW: int, mapH: int | int | NativeName | Vision |  |  |
| `DET_COUNT` |  | int | NativeName | Vision |  |  |
| `DET_X` | index: int | int | NativeName | Vision |  |  |
| `DET_Y` | index: int | int | NativeName | Vision |  |  |
| `DET_W` | index: int | int | NativeName | Vision |  |  |
| `DET_H` | index: int | int | NativeName | Vision |  |  |
| `ENCODE` | array: byte[], type: string = "utf8" | string | StdlibSource |  |  |  |
| `JQ` | json: string, query: string | string | StdlibSource |  |  |  |
| `READFILE` | path: string | string | StdlibSource | File |  |  |
| `WRITEFILE` | path: string, data: string | void | StdlibSource | File |  |  |
| `APPENDFILE` | path: string, data: string | void | StdlibSource | File |  |  |
<!-- END GENERATED: builtins -->

> 表体由同一测试从 `src/EasyCon.Script/Binding/BuiltinFunctions.cs` 的能力清单（`Manifest`）生成并校验：
> `__` 前缀符号为宿主洞函数（lib-only 或内联打洞），备注「运行时值」为 ABI 运行时值而非脚本可调用函数。
> 各函数语义见正文「第十部分：内置函数」等章节，路由语义见 `Binding/BuiltinFunctions.Manifest`。

### C. 类型对照表

| ECS 类型 | 说明 | 大小 |
|----------|------|------|
| INT | 32位有符号整数 | 4字节 |
| UINT | 32位无符号整数 | 4字节 |
| UINT64 | 64位无符号整数 | 8字节 |
| BYTE | 8位无符号整数 | 1字节 |
| DOUBLE | 双精度浮点 | 8字节 |
| BOOL | 布尔值 | 4字节 |
| STRING | 字符串 | 指针大小 |
| PTR | 原生指针 | 指针大小 |
| TYPE[] | 动态数组 | - |
| TYPE[N] | 固定长度数组 | - |

### D. 运算符完整列表

| 类型 | 运算符 |
|------|--------|
| 算术 | + - * / \ % |
| 位运算 | & \| ^ ~ << >> |
| 比较 | == != < > <= >= |
| 逻辑 | and or not |
| 字符串 | & + in |
| 赋值 | = += -= *= /= \= %= &= \|= ^= <<= >>= |
