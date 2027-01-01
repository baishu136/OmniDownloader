import xml.etree.ElementTree as ET

from tools.audit_localization import ROOT, audit, android_tables, owned_ui_keys


def test_native_settings_titles_and_search_descriptions_are_audited():
    keys = owned_ui_keys()
    assert '开机自动启动' in keys
    assert 'Ctrl+V 快速解析' in keys
    assert '后台监听下载规则' in keys
    assert '支持自定义录制、冲突检测、禁用与恢复默认' in keys
    assert '随 Windows 登录自动后台启动客户端' in keys
    assert 'startup boot autostart 开机 自启' not in keys


def test_all_owned_static_ui_copy_has_locale_entries_and_safe_placeholders():
    report = audit()
    assert not report['errors'], '\n'.join(report['errors'])


def test_winui_switch_labels_do_not_fall_back_to_windows_language():
    # Default On/Off labels follow Windows even when the app language differs.
    root = ROOT / 'windows/winui3/src/OmniDownloader.WinUI'
    for path in root.rglob('*.xaml'):
        if {'bin', 'obj'} & set(path.parts):
            continue
        for switch in ET.parse(path).iterfind('.//{*}ToggleSwitch'):
            for prop in ('OnContent', 'OffContent'):
                if switch.get(prop) == '':  # intentionally textless switch
                    continue
                assert any(key.endswith('}Localized.' + prop) and value
                           for key, value in switch.attrib.items()), (path, prop, switch.attrib)


def test_download_type_labels_match_on_all_android_surfaces():
    tables = android_tables()
    for language, names in {
        'zh-CN': ('视频', '纯画面', '音频', 'GIF'),
        'zh-TW': ('視頻', '純畫面', '音訊', 'GIF'),
        'en': ('Video', 'Video only', 'Audio', 'GIF'),
        'ja': ('動画', '映像のみ', '音声', 'GIF'),
    }.items():
        table = tables[language]
        for prefix in ('tab', 'badge'):
            assert tuple(table[prefix + field] for field in ('Video', 'Mute', 'Audio', 'Gif')) == names
        assert table['typeVideo'] == names[0] and table['typeAudio'] == names[2]
