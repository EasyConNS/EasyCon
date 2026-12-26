#!/usr/bin/env bash
# EasyCon CLI (ezcon) 安装脚本 —— 类比 DSH 桌面端「管理 dsh 命令… → 安装/移除」
# 把 .app 内置的 ezcon 软链到 /usr/local/bin，使其在终端中作为系统命令可用。
#
# 用法:
#   bash ci/install-ezcon.sh [install|remove|status] [-f|--force]
#
#   install (默认)  创建/修复软链 /usr/local/bin/ezcon -> <app>/Contents/MacOS/ezcon
#   remove          移除该软链（只移除指向本 app 的软链，不动其它 ezcon）
#   status          查看当前 app、CLI、软链与 PATH 状态
#   -f, --force     目标位置被非本脚本的条目占用时强制替换
#
# 可覆盖:
#   EASYCON_APP=<app路径>   指定 .app 位置（默认自动探测）
#   EASYCON_LINK=<路径>    指定软链位置（默认 /usr/local/bin/ezcon）

set -e
set -u

# ---------- 常量与参数 ----------
LINK_NAME="ezcon"
DEFAULT_LINK_DIR="/usr/local/bin"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
FORCE=0
MODE="install"

for arg in "$@"; do
    case "$arg" in
        install|add)     MODE="install" ;;
        remove|uninstall|delete) MODE="remove" ;;
        status|check)    MODE="status" ;;
        -f|--force)      FORCE=1 ;;
        -h|--help)
            sed -n '2,16p' "${BASH_SOURCE[0]}"
            exit 0
            ;;
        *)
            echo "未知参数: $arg" >&2
            echo "用法: bash ci/install-ezcon.sh [install|remove|status] [-f|--force]" >&2
            exit 2
            ;;
    esac
done

LINK_PATH="${EASYCON_LINK:-$DEFAULT_LINK_DIR/$LINK_NAME}"

# ---------- 平台检查 ----------
if [ "$(uname -s)" != "Darwin" ]; then
    echo "错误: 此脚本仅用于 macOS（当前 $(uname -s)）。" >&2
    exit 1
fi

# ---------- 定位 .app ----------
# 优先级: 脚本位于 .app 内 > EASYCON_APP > /Applications > ~/Applications > mdfind
find_app() {
    # 场景 A: 脚本随 .app 发布，位于 <App>.app/Contents/Resources/
    case "$SCRIPT_DIR" in
        *"/Contents/Resources")
            local app
            app="$(cd "$SCRIPT_DIR/../.." && pwd)"
            case "$app" in
                *.app) echo "$app"; return 0 ;;
            esac
            ;;
    esac

    # 场景 B: 外部指定
    if [ -n "${EASYCON_APP:-}" ] && [ -d "$EASYCON_APP" ]; then
        echo "$EASYCON_APP"; return 0
    fi

    # 场景 C: 常见安装位置
    if [ -d "/Applications/EasyCon.app" ]; then
        echo "/Applications/EasyCon.app"; return 0
    fi
    if [ -d "$HOME/Applications/EasyCon.app" ]; then
        echo "$HOME/Applications/EasyCon.app"; return 0
    fi

    # 场景 D: Spotlight 按 bundle id 查找
    if command -v mdfind >/dev/null 2>&1; then
        local found
        found="$(mdfind "kMDItemCFBundleIdentifier == 'com.easycon.avalonia'" 2>/dev/null | head -n 1)"
        if [ -n "$found" ] && [ -d "$found" ]; then
            echo "$found"; return 0
        fi
    fi
    return 1
}

if ! APP_PATH="$(find_app)"; then
    echo "错误: 未找到 EasyCon.app。" >&2
    echo "请把 EasyCon.app 放入 /Applications，或用 EASYCON_APP=<路径> 指定。" >&2
    exit 1
fi

CLI_PATH="$APP_PATH/Contents/MacOS/$LINK_NAME"

if [ ! -x "$CLI_PATH" ]; then
    echo "错误: CLI 不存在或不可执行: $CLI_PATH" >&2
    echo "请确认 .app 是 ci/macos-app.sh 打包的完整版本（内含 ezcon）。" >&2
    exit 1
fi

# ---------- 辅助函数 ----------
need_sudo() {
    if [ "$(id -u)" -eq 0 ]; then
        SUDO=""
    else
        SUDO="sudo"
    fi
}

# 判断 $LINK_PATH 是否是指向本 app 的软链
is_our_link() {
    [ -L "$LINK_PATH" ] || return 1
    local target
    target="$(readlink "$LINK_PATH")"
    [ "$target" = "$CLI_PATH" ]
}

# ---------- status ----------
if [ "$MODE" = "status" ]; then
    echo "EasyCon CLI 安装状态"
    echo "  App:     $APP_PATH"
    echo "  CLI:     $CLI_PATH"
    echo "  软链:    $LINK_PATH"
    if is_our_link; then
        echo "  状态:    已安装（指向本 app）"
    elif [ -L "$LINK_PATH" ]; then
        echo "  状态:    软链存在，但指向其它位置: $(readlink "$LINK_PATH")"
    elif [ -e "$LINK_PATH" ]; then
        echo "  状态:    目标被非软链文件占用"
    else
        echo "  状态:    未安装"
    fi
    echo "  PATH:    $(command -v ezcon 2>/dev/null || echo '未找到 ezcon')"
    exit 0
fi

# ---------- remove ----------
if [ "$MODE" = "remove" ]; then
    if [ ! -e "$LINK_PATH" ] && [ ! -L "$LINK_PATH" ]; then
        echo "未安装: $LINK_PATH 不存在，无需移除。"
        exit 0
    fi
    if ! is_our_link && [ "$FORCE" -ne 1 ]; then
        echo "错误: $LINK_PATH 不是指向本 app 的软链，拒绝移除。" >&2
        echo "如确认要删除，请加 --force。" >&2
        exit 1
    fi
    need_sudo
    $SUDO rm -f "$LINK_PATH"
    echo "已移除: $LINK_PATH"
    exit 0
fi

# ---------- install ----------
if is_our_link; then
    echo "已安装且指向本 app: $LINK_PATH -> $CLI_PATH"
else
    if [ -e "$LINK_PATH" ] || [ -L "$LINK_PATH" ]; then
        if [ "$FORCE" -ne 1 ]; then
            echo "错误: $LINK_PATH 已被占用（$(readlink "$LINK_PATH" 2>/dev/null || echo '非软链文件')）。" >&2
            echo "如确认要替换，请加 --force；或先执行 remove。" >&2
            exit 1
        fi
    fi
    need_sudo
    $SUDO mkdir -p "$(dirname "$LINK_PATH")"
    $SUDO ln -sfn "$CLI_PATH" "$LINK_PATH"
    echo "已安装: $LINK_PATH -> $CLI_PATH"
fi

# ---------- 验证 ----------
if ! "$CLI_PATH" --help >/dev/null 2>&1; then
    echo "警告: CLI 无法执行 --help，请手动检查: $CLI_PATH --help" >&2
fi
echo "验证:"
echo "  which ezcon: $(command -v ezcon 2>/dev/null || echo '未找到（检查 PATH 是否包含 '$(dirname "$LINK_PATH")'）')"
echo "  ezcon --help 可正常输出即表示安装成功。"
