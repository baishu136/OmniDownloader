#!/bin/bash
# 修复预编译 FFmpegKit 框架在 iOS 26 上的 dyld 启动闪退：
# 旧版框架将 CoreMedia C 符号错绑为 @rpath/libswiftCoreMedia.dylib，
# 而 iOS 26 不再由 libswiftCoreMedia.dylib 重导出该符号，需改指系统 CoreMedia.framework。
set -euo pipefail

FRAMEWORKS_DIR="${TARGET_BUILD_DIR:-}/${FRAMEWORKS_FOLDER_PATH:-}"
if [ -z "${FRAMEWORKS_DIR}" ] || [ ! -d "${FRAMEWORKS_DIR}" ]; then
    exit 0
fi

OLD_DYLIB="@rpath/libswiftCoreMedia.dylib"
NEW_DYLIB="/System/Library/Frameworks/CoreMedia.framework/CoreMedia"

patched_count=0

for fw in "${FRAMEWORKS_DIR}"/*.framework; do
    [ -d "${fw}" ] || continue
    fw_name="$(basename "${fw}" .framework)"
    bin="${fw}/${fw_name}"
    [ -f "${bin}" ] || continue

    if ! /usr/bin/otool -L "${bin}" | /usr/bin/grep -Fq "${OLD_DYLIB}"; then
        continue
    fi

    echo "[fix_ffmpeg_coremedia_ios26] Patching ${fw_name}: ${OLD_DYLIB} -> ${NEW_DYLIB}"
    /usr/bin/install_name_tool -change "${OLD_DYLIB}" "${NEW_DYLIB}" "${bin}"

    if /usr/bin/otool -L "${bin}" | /usr/bin/grep -Fq "${OLD_DYLIB}"; then
        echo "error: ${fw_name} still references ${OLD_DYLIB} after install_name_tool" >&2
        exit 1
    fi

    if [ "${CODE_SIGNING_ALLOWED:-NO}" = "YES" ] && [ -n "${EXPANDED_CODE_SIGN_IDENTITY:-}" ]; then
        if [ "${EXPANDED_CODE_SIGN_IDENTITY}" = "-" ]; then
            /usr/bin/codesign --force --sign "-" --timestamp=none "${fw}"
        else
            /usr/bin/codesign --force --sign "${EXPANDED_CODE_SIGN_IDENTITY}" --preserve-metadata=identifier,entitlements "${fw}"
        fi
    fi

    patched_count=$((patched_count + 1))
done

echo "[fix_ffmpeg_coremedia_ios26] Completed (${patched_count} framework(s) updated)."
