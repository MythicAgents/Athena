import asyncio
import importlib.util
import json
import pathlib
import sys
import types
from unittest.mock import AsyncMock, patch

import pytest
from mythic_container.MythicCommandBase import PTTaskMessageAllData

_PKG_NAME = "_athena_agent_functions"
_AGENT_FUNCTIONS_DIR = pathlib.Path(__file__).resolve().parents[1]


def _ensure_pkg():
    if _PKG_NAME not in sys.modules:
        pkg = types.ModuleType(_PKG_NAME)
        pkg.__path__ = [str(_AGENT_FUNCTIONS_DIR)]
        pkg.__package__ = _PKG_NAME
        sys.modules[_PKG_NAME] = pkg


def _load_mod(filename: str, mod_suffix: str):
    _ensure_pkg()
    mod_name = f"{_PKG_NAME}.{mod_suffix}"
    if mod_name in sys.modules:
        return sys.modules[mod_name]
    spec = importlib.util.spec_from_file_location(mod_name, _AGENT_FUNCTIONS_DIR / filename)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[mod_name] = module
    spec.loader.exec_module(module)
    return module


def _make_task_data(
    args_cls,
    params: str | dict,
    *,
    raw_command_line: str | None = None,
    location: str = "command_line",
) -> PTTaskMessageAllData:
    encoded = json.dumps(params) if isinstance(params, dict) else params
    raw = raw_command_line if raw_command_line is not None else encoded
    task_data = PTTaskMessageAllData(
        task={
            "id": 55,
            "params": encoded,
            "original_params": raw,
            "tasking_location": location,
            "parameter_group_name": "Default",
        },
        payload={
            "os": "Linux",
            "uuid": "11111111-2222-3333-4444-555555555555",
            "payload_type": "athena",
        },
        build_parameters=[],
        args=args_cls,
    )
    if isinstance(params, dict) and hasattr(task_data.args, "parse_dictionary"):
        asyncio.run(task_data.args.parse_dictionary(params))
    else:
        asyncio.run(task_data.args.parse_arguments())
    asyncio.run(task_data.args.verify_required_args_have_values())
    return task_data


def _make_cmd(cmd_cls):
    return cmd_cls(
        agent_path=pathlib.Path("."),
        agent_code_path=".",
        agent_browserscript_path=pathlib.Path("."),
    )


ls_mod = _load_mod("ls.py", "ls")
download_mod = _load_mod("download.py", "download")
rm_mod = _load_mod("rm.py", "rm")
upload_mod = _load_mod("upload.py", "upload")
cat_mod = _load_mod("cat.py", "cat")
cd_mod = _load_mod("cd.py", "cd")
mkdir_mod = _load_mod("mkdir.py", "mkdir")
cp_mod = _load_mod("cp.py", "cp")
mv_mod = _load_mod("mv.py", "mv")
timestomp_mod = _load_mod("timestomp.py", "timestomp")
tail_mod = _load_mod("tail.py", "tail")
zip_mod = _load_mod("zip.py", "zip")
zip_download_mod = _load_mod("zip-download.py", "zip_download")
zip_inspect_mod = _load_mod("zip-inspect.py", "zip_inspect")
path_utilities = sys.modules[f"{_PKG_NAME}.athena_utils.path_utilities"]


class TestPathUtilities:
    def test_unc_non_admin_share_rebuilds_with_windows_backslashes(self):
        host, folder, file_name = path_utilities.parse_file_path(r"\\server\share\file.txt")
        assert (host, folder, file_name) == ("server", "share", "file.txt")
        assert path_utilities.build_file_path(None, folder, file_name, is_windows=True) == r"share\file.txt"

    def test_posix_paths_with_backslashes_and_colons_are_not_mangled(self):
        assert path_utilities.parse_file_path(r"/tmp/foo\bar.txt") == (None, "/tmp", r"foo\bar.txt")
        assert path_utilities.parse_file_path("a:b") == (None, None, "a:b")
        assert path_utilities.parse_file_path(r"foo\bar.txt", is_windows=False) == (None, None, r"foo\bar.txt")

    def test_windows_drive_paths_still_parse_as_windows(self):
        assert path_utilities.parse_file_path(r"C:\Users\alice\doc.txt") == (None, r"C:\Users\alice", "doc.txt")
        assert path_utilities.parse_file_path("C:\\") == (None, "C:\\", None)
        assert path_utilities.parse_file_path("C:") == (None, "C:", None)
        assert path_utilities.build_file_path(None, "C:", "Users") == r"C:\Users"


class TestFileBrowserIntegration:
    def test_ls_preserves_file_browser_file_field_and_handles_cli_flags(self):
        fb_td = _make_task_data(
            ls_mod.DirectoryListArguments,
            {"host": "linuxbox", "path": "/", "file": "etc", "full_path": "/etc"},
            location="file_browser",
        )
        assert fb_td.args.get_arg("host") == "linuxbox"
        assert fb_td.args.get_arg("path") == "/"
        assert fb_td.args.get_arg("file") == "etc"

        # Mythic CLI flags arrive as JSON in command_line while raw_command_line stays "-path /etc"
        cli_flag_td = _make_task_data(
            ls_mod.DirectoryListArguments,
            json.dumps({"path": "/etc"}),
            raw_command_line="-path /etc",
        )
        assert cli_flag_td.args.get_arg("path") == "/etc"

        # Raw UNC CLI preserves Windows backslashes for non-admin share
        unc_td = _make_task_data(ls_mod.DirectoryListArguments, r"\\DC01\share\nested.txt")
        assert unc_td.args.get_arg("host") == "DC01"
        assert unc_td.args.get_arg("path") == r"share\nested.txt"

    def test_download_file_browser_and_cli_display_params(self):
        fb_td = _make_task_data(
            download_mod.DownloadArguments,
            {"host": "linuxbox", "path": "/etc", "file": "passwd", "full_path": "/etc/passwd"},
            location="file_browser",
        )
        fb_resp = asyncio.run(_make_cmd(download_mod.DownloadCommand).create_go_tasking(fb_td))
        assert fb_resp.DisplayParams == "/etc/passwd on linuxbox"

        cli_td = _make_task_data(download_mod.DownloadArguments, json.dumps({"path": "/etc/passwd"}))
        cli_resp = asyncio.run(_make_cmd(download_mod.DownloadCommand).create_go_tasking(cli_td))
        assert cli_resp.DisplayParams == "/etc/passwd"

        unc_td = _make_task_data(
            download_mod.DownloadArguments,
            json.dumps({"path": r"\\fileserver\share\report.docx"}),
        )
        assert unc_td.args.get_arg("host") == "fileserver"
        assert unc_td.args.get_arg("path") == r"share\report.docx"

        flag_td = _make_task_data(
            download_mod.DownloadArguments,
            json.dumps({"path": r"\\fileserver\share\report.docx", "chunk_size": 65536}),
        )
        assert flag_td.args.get_arg("host") == "fileserver"
        assert flag_td.args.get_arg("path") == r"share\report.docx"
        assert flag_td.args.get_arg("chunk_size") == 65536

        flag_local_td = _make_task_data(
            download_mod.DownloadArguments,
            json.dumps({"path": "/etc/passwd", "host": "box1"}),
        )
        assert flag_local_td.args.get_arg("path") == "/etc/passwd"
        assert flag_local_td.args.get_arg("host") == "box1"

    def test_rm_file_browser_and_cli_flags(self):
        fb_td = _make_task_data(
            rm_mod.RmArguments,
            {"host": "linuxbox", "path": "/tmp", "file": "junk.txt", "full_path": "/tmp/junk.txt"},
            location="file_browser",
        )
        assert fb_td.args.get_arg("path") == "/tmp"
        assert fb_td.args.get_arg("file") == "junk.txt"

        cli_flag_td = _make_task_data(
            rm_mod.RmArguments,
            json.dumps({"path": "/tmp/junk.txt"}),
            raw_command_line="-Path /tmp/junk.txt",
        )
        assert cli_flag_td.args.get_arg("path") == "/tmp/junk.txt"

    def test_upload_handles_whitespace_path_and_remote_host(self):
        td = _make_task_data(
            upload_mod.UploadArguments,
            {
                "file": "11111111-2222-4333-8444-555555555555",
                "path": "   ",
                "filename": '"drop.bin"',
                "host": "DC01",
            },
        )
        assert td.args.get_arg("path") == ""
        assert td.args.get_arg("filename") == "drop.bin"
        assert td.args.get_arg("host") == "DC01"
        with patch.object(upload_mod, "get_mythic_file_name", new=AsyncMock(return_value="orig.bin")):
            resp = asyncio.run(_make_cmd(upload_mod.UploadCommand).create_go_tasking(td))
        assert resp.Success is True
        assert "on DC01" in resp.DisplayParams

        # Omitting filename defaults to Mythic's original file name and writes it back to args
        default_name_td = _make_task_data(
            upload_mod.UploadArguments,
            {
                "file": "11111111-2222-4333-8444-555555555555",
                "path": "/tmp",
            },
        )
        with patch.object(upload_mod, "get_mythic_file_name", new=AsyncMock(return_value="payload.bin")):
            resp2 = asyncio.run(_make_cmd(upload_mod.UploadCommand).create_go_tasking(default_name_td))
        assert resp2.Success is True
        assert default_name_td.args.get_arg("filename") == "payload.bin"


class TestFixedCliPathParsers:
    def test_cp_mv_timestomp_preserve_spaces_apostrophes_and_backslashes(self):
        cp_td = _make_task_data(
            cp_mod.CpArguments,
            json.dumps({"source": r"C:\Program Files\O'Brien\src.txt", "destination": r"C:\Temp\My Dir\dst.txt"}),
        )
        assert cp_td.args.get_arg("source") == r"C:\Program Files\O'Brien\src.txt"
        assert cp_td.args.get_arg("destination") == r"C:\Temp\My Dir\dst.txt"

        mv_td = _make_task_data(
            mv_mod.MvArguments,
            json.dumps({"source": "/Users/O'Brien/a.txt", "destination": "/Library/Application Support/b.txt"}),
        )
        assert mv_td.args.get_arg("source") == "/Users/O'Brien/a.txt"
        assert mv_td.args.get_arg("destination") == "/Library/Application Support/b.txt"

        ts_td = _make_task_data(
            timestomp_mod.TimestompArguments,
            json.dumps({"source": r"C:\Windows\System32\calc.exe", "destination": r"C:\Program Files\app\evil.exe"}),
        )
        assert ts_td.args.get_arg("source") == r"C:\Windows\System32\calc.exe"
        assert ts_td.args.get_arg("destination") == r"C:\Program Files\app\evil.exe"

    def test_tail_supports_json_paths_with_spaces_and_defaults(self):
        flag_td = _make_task_data(
            tail_mod.TailArguments,
            json.dumps({"path": "/var/log/my app.log", "lines": 25, "watch": True}),
        )
        assert flag_td.args.get_arg("path") == "/var/log/my app.log"
        assert flag_td.args.get_arg("lines") == 25
        assert flag_td.args.get_arg("watch") is True

        bare_td = _make_task_data(
            tail_mod.TailArguments,
            json.dumps({"path": r"C:\Program Files\App\app.log"}),
        )
        assert bare_td.args.get_arg("path") == r"C:\Program Files\App\app.log"
        assert bare_td.args.get_arg("lines") == 5
        assert bare_td.args.get_arg("watch") is False

    def test_zip_zip_download_and_zip_inspect(self):
        zip_td = _make_task_data(
            zip_mod.ZipArguments,
            json.dumps({"source": r"C:\My Folder", "destination": r"C:\Temp\out.zip"}),
        )
        assert zip_td.args.get_arg("source") == r"C:\My Folder"
        assert zip_td.args.get_arg("destination") == r"C:\Temp\out.zip"

        single_dl = _make_task_data(
            zip_download_mod.ZipDlArguments,
            json.dumps({"source": r"C:\Users\alice\docs"}),
        )
        resp_single = asyncio.run(_make_cmd(zip_download_mod.ZipDlCommand).create_go_tasking(single_dl))
        assert resp_single.Success is True
        assert single_dl.args.get_arg("source") == r"C:\Users\alice\docs"
        assert single_dl.args.get_arg("destination") == ""

        force_dl = _make_task_data(
            zip_download_mod.ZipDlArguments,
            json.dumps({"source": "/var/data", "force": True}),
        )
        assert force_dl.args.get_arg("source") == "/var/data"
        assert force_dl.args.get_arg("force") is True

        staged_dl = _make_task_data(
            zip_download_mod.ZipDlArguments,
            json.dumps(
                {
                    "source": "/var/data",
                    "destination": "/tmp/stage.zip",
                    "cleanup": True,
                    "chunk_size": 131072,
                }
            ),
        )
        asyncio.run(_make_cmd(zip_download_mod.ZipDlCommand).create_go_tasking(staged_dl))
        assert staged_dl.args.get_arg("write") is True
        assert staged_dl.args.get_arg("cleanup") is True
        assert staged_dl.args.get_arg("chunk_size") == 131072

        inspect_td = _make_task_data(
            zip_inspect_mod.ZipInspectArguments,
            json.dumps({"path": '"/tmp/my archive.zip"'}),
        )
        assert inspect_td.args.get_arg("path") == "/tmp/my archive.zip"

    def test_mkdir_cat_cd_reject_empty_and_strip_whitespace_around_quotes(self):
        with pytest.raises(ValueError):
            _make_task_data(mkdir_mod.MkdirArguments, '""')
        mk_td = _make_task_data(mkdir_mod.MkdirArguments, '  "/tmp/new dir"  ')
        assert mk_td.args.get_arg("path") == "/tmp/new dir"

        cat_td = _make_task_data(cat_mod.CatArguments, "  '/etc/hosts'  ")
        assert cat_td.args.get_arg("path") == "/etc/hosts"

        cd_td = _make_task_data(cd_mod.CdArguments, '  "~/Documents"  ')
        assert cd_td.args.get_arg("path") == "~/Documents"
