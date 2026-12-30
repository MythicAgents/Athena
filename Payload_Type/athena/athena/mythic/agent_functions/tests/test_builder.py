import asyncio
import importlib.util
import json
import re
import subprocess
import os
import pathlib
import sys
import types
import xml.etree.ElementTree as ET
import zipfile
from unittest.mock import AsyncMock, MagicMock, patch

import pytest
from mythic_container.PayloadBuilder import (
    BuildStatus,
    C2ProfileParameters,
    CommandList,
)

# Load builder.py inside a synthetic package anchored at agent_functions/ so relative
# imports (`.athena_utils`) work without placing agent_functions/ on sys.path (where
# agent_functions/token.py would shadow stdlib `token`).
_PKG_NAME = "_athena_agent_functions"
_AGENT_FUNCTIONS_DIR = pathlib.Path(__file__).resolve().parents[1]


def _load_builder_module():
    if _PKG_NAME not in sys.modules:
        pkg = types.ModuleType(_PKG_NAME)
        pkg.__path__ = [str(_AGENT_FUNCTIONS_DIR)]
        pkg.__package__ = _PKG_NAME
        sys.modules[_PKG_NAME] = pkg
    mod_name = f"{_PKG_NAME}.builder"
    if mod_name in sys.modules:
        return sys.modules[mod_name]
    spec = importlib.util.spec_from_file_location(mod_name, _AGENT_FUNCTIONS_DIR / "builder.py")
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[mod_name] = module
    spec.loader.exec_module(module)
    return module


builder = _load_builder_module()


def _make_builder(
    selected_os: str = "Windows",
    params: dict | None = None,
    c2_profiles: list[tuple[str, dict]] | None = None,
    commands: list[str] | None = None,
    agent_code_path: pathlib.Path | None = None,
):
    c2info = [
        C2ProfileParameters(c2profile={"name": name}, parameters=c2_params)
        for name, c2_params in (
            c2_profiles
            if c2_profiles is not None
            else [("http", {"callback_host": "https://example.com", "callback_port": "443"})]
        )
    ]
    agent = builder.athena(
        uuid="11111111-2222-3333-4444-555555555555",
        c2info=c2info,
        filename="athena.zip",
        selected_os=selected_os,
        commands=CommandList(commands if commands is not None else ["whoami"]),
    )
    if agent_code_path is not None:
        agent.agent_code_path = agent_code_path

    defaults = {
        "self-contained": True,
        "trimmed": False,
        "compressed": True,
        "single-file": True,
        "arch": "x64",
        "configuration": "Release",
        "obfuscate": False,
        "invariantglobalization": False,
        "usesystemresourcekeys": False,
        "stacktracesupport": True,
        "assemblyname": "TestAgent",
        "output-type": "binary",
    }
    if params:
        defaults.update(params)

    agent.get_parameter = lambda name: defaults[name]
    return agent


def _create_fake_agent_code(base_dir: pathlib.Path) -> pathlib.Path:
    code_dir = base_dir / "agent_code"

    # AthenaCore
    core_dir = code_dir / "AthenaCore"
    (core_dir / "Config").mkdir(parents=True)
    (core_dir / "AthenaCore.csproj").write_text(
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
        "  <!-- Preserve this comment -->\n"
        "  <ItemGroup>\n"
        "    <ProjectReference Include=\"..\\Agent.Models\\Agent.Models.csproj\" />\n"
        "  </ItemGroup>\n"
        "</Project>\n",
        encoding="utf-8",
    )
    (core_dir / "Config" / "AgentConfig.cs").write_text(
        "// static agent config implementation\n",
        encoding="utf-8",
    )
    (core_dir / "Config" / "AgentBuildConfig.cs").write_text(
        "// default build config\n",
        encoding="utf-8",
    )
    (core_dir / "Roots.xml").write_text(
        "<linker>\n\t<assembly fullname=\"System.Runtime\"/>\n</linker>\n",
        encoding="utf-8",
    )

    # Profiles
    for profile_dir_name, cfg_file, impl_file in (
        ("Agent.Profiles.Http", "HttpProfileConfig.cs", "HttpProfile.cs"),
        ("Agent.Profiles.Httpx", "HttpxProfileConfig.cs", "HttpxProfile.cs"),
        ("Agent.Profiles.Dns", "DnsProfileConfig.cs", "DnsProfile.cs"),
        ("Agent.Profiles.Tcp", "TcpProfileConfig.cs", "TcpProfile.cs"),
    ):
        pdir = code_dir / profile_dir_name
        pdir.mkdir(parents=True)
        (pdir / f"{profile_dir_name}.csproj").write_text("<Project />\n", encoding="utf-8")
        (pdir / impl_file).write_text("// static profile implementation\n", encoding="utf-8")
        (pdir / cfg_file).write_text("// default config\n", encoding="utf-8")

    # Crypto
    for crypto in ("Agent.Crypto.Aes", "Agent.Crypto.None"):
        cdir = code_dir / crypto
        cdir.mkdir(parents=True)
        (cdir / f"{crypto}.csproj").write_text("<Project />\n", encoding="utf-8")

    # Commands (including OS-specific variant and python command)
    for cmd in ("whoami", "ds", "tcp", "inject-shellcode", "inject-shellcode-linux", "python-exec"):
        cmd_dir = code_dir / cmd
        cmd_dir.mkdir(parents=True)
        (cmd_dir / f"{cmd}.csproj").write_text("<Project />\n", encoding="utf-8")

    # Ignored artifacts that must NOT be copied to temp build dir
    for ignored in (
        code_dir / "AthenaCore" / "bin" / "stale.dll",
        code_dir / "AthenaCore" / "obj" / "project.assets.json",
        code_dir / "Tests" / "Agent.Tests" / "Test.cs",
        code_dir / "__pycache__" / "junk.pyc",
    ):
        ignored.parent.mkdir(parents=True, exist_ok=True)
        ignored.write_text("stale", encoding="utf-8")

    return code_dir


class TestStringAndConfigRenderHelpers:
    def test_escape_csharp_string(self):
        raw = 'DOMAIN\\user"name\r\nline2\0end'
        assert builder._escape_csharp_string(raw) == 'DOMAIN\\\\user\\"name\\r\\nline2\\0end'

    def test_render_http_profile_config_case_insensitive_headers_and_escaping(self):
        params = {
            "callback_host": "https://c2.example",
            "callback_port": "8443",
            "get_uri": "api/get",
            "query_path_name": "q",
            "post_uri": "api/post",
            "proxy_host": "http://proxy.local",
            "proxy_port": "8080",
            "proxy_user": r'ACME\svc"1',
            "proxy_pass": r'p@ss\word',
            "headers": {
                "host": "cdn.example",
                "user-agent": 'Mozilla/5.0 "Custom"',
                "X-Custom": r"a\b",
            },
        }
        rendered = builder._render_http_profile_config(params)
        assert "internal sealed class HttpProfileConfig" in rendered
        assert 'CallbackHost = "https://c2.example",' in rendered
        assert "CallbackPort = 8443," in rendered
        assert 'GetUri = "api/get",' in rendered
        assert 'QueryPath = "q",' in rendered
        assert 'PostUri = "api/post",' in rendered
        assert 'HostHeader = "cdn.example",' in rendered
        assert 'UserAgent = "Mozilla/5.0 \\"Custom\\"",' in rendered
        assert 'ProxyHost = "http://proxy.local",' in rendered
        assert 'ProxyPort = "8080",' in rendered
        assert r'ProxyUser = "ACME\\svc\"1",' in rendered
        assert r'ProxyPass = "p@ss\\word",' in rendered
        assert 'CustomHeaders = [new KeyValuePair<string, string>("X-Custom", "a\\\\b")],' in rendered

    def test_render_http_profile_config_empty_defaults(self):
        rendered = builder._render_http_profile_config({})
        assert "CallbackPort = 80," in rendered
        assert 'UserAgent = "",' in rendered
        assert 'HostHeader = "",' in rendered
        assert "CustomHeaders = []," in rendered

    @pytest.mark.parametrize("bad_port", ["not-a-port", "0", "-1", "70000"])
    def test_render_http_profile_config_rejects_invalid_port(self, bad_port):
        with pytest.raises(ValueError, match="callback_port"):
            builder._render_http_profile_config({"callback_port": bad_port})

    def test_render_websocket_profile_config_escapes_domain_front(self):
        rendered = builder._render_websocket_profile_config(
            {
                "callback_host": "wss://ws.example",
                "callback_port": 443,
                "ENDPOINT_REPLACE": "ws/v1",
                "USER_AGENT": "WSAgent/1.0",
                "domain_front": 'front."example"',
            }
        )
        assert "namespace Agent.Profiles.Websocket" in rendered
        assert "internal sealed class WebsocketProfileConfig" in rendered
        assert 'CallbackHost = "wss://ws.example",' in rendered
        assert "CallbackPort = 443," in rendered
        assert 'Endpoint = "ws/v1",' in rendered
        assert 'UserAgent = "WSAgent/1.0",' in rendered
        assert 'HostHeader = "front.\\"example\\"",' in rendered

    def test_render_smb_profile_config(self):
        rendered = builder._render_smb_profile_config({"pipename": r"athena\pipe"})
        assert "internal sealed class SmbProfileConfig" in rendered
        assert r'PipeName = "athena\\pipe",' in rendered

    def test_render_discord_profile_config(self):
        rendered = builder._render_discord_profile_config(
            {"discord_token": "tok-123", "bot_channel": "123456789012345678"}
        )
        assert "internal sealed class DiscordProfileConfig" in rendered
        assert 'Token = "tok-123",' in rendered
        assert "ChannelId = 123456789012345678UL," in rendered

    @pytest.mark.parametrize("bad_channel", ["abc", "-5"])
    def test_render_discord_profile_config_rejects_invalid_channel(self, bad_channel):
        with pytest.raises(ValueError, match="bot_channel"):
            builder._render_discord_profile_config({"bot_channel": bad_channel})

    def test_render_github_profile_config(self):
        rendered = builder._render_github_profile_config(
            {
                "personal_access_token": "ghp_secret",
                "github_username": "octo",
                "github_repo": "c2repo",
                "server_issue_number": "10",
                "client_issue_number": 11,
            }
        )
        assert "internal sealed class GitHubProfileConfig" in rendered
        assert 'Token = "ghp_secret",' in rendered
        assert 'Owner = "octo",' in rendered
        assert 'Repo = "c2repo",' in rendered
        assert "ServerIssue = 10," in rendered
        assert "ClientIssue = 11," in rendered

    def test_render_zoom_profile_config_defaults_and_fallbacks(self):
        rendered = builder._render_zoom_profile_config(
            {
                "account_id": "acc1",
                "client_id": "cid",
                "client_secret": r'sec\ret"',
                "user_id": "svc-c2@example.com",
                "channel_id": "ch",
            }
        )
        assert "internal sealed class ZoomProfileConfig" in rendered
        assert 'AccountId = "acc1",' in rendered
        assert 'ClientId = "cid",' in rendered
        assert r'ClientSecret = "sec\\ret\"",' in rendered
        assert 'UserId = "svc-c2@example.com",' in rendered
        assert 'ChannelId = "ch",' in rendered
        assert 'ApiBase = "https://api.zoom.us/v2",' in rendered
        assert 'OAuthBase = "https://zoom.us/oauth",' in rendered

    @pytest.mark.parametrize("bad_user_id", [None, "", "   ", "me", "ME", " Me "])
    def test_render_zoom_profile_config_rejects_missing_or_me_user_id(self, bad_user_id):
        params = {"account_id": "acc1", "client_id": "cid", "client_secret": "sec", "channel_id": "ch"}
        if bad_user_id is not None:
            params["user_id"] = bad_user_id
        with pytest.raises(ValueError, match="user_id"):
            builder._render_zoom_profile_config(params)

    def test_render_httpx_profile_config_json_and_toml_with_file_rpc(self):
        json_cfg = json.dumps(
            {
                "name": "corp",
                "get": {
                    "verb": "GET",
                    "uris": ["/status"],
                    "client": {
                        "headers": {"User-Agent": "UA/1"},
                        "domain_specific_headers": {"https://b.example": {"Host": "cdn.example"}},
                        "parameters": {"k": "v"},
                        "message": {"location": "query", "name": "q"},
                        "transforms": [{"action": "base64url", "value": ""}],
                    },
                    "server": {"transforms": [{"action": "xor", "value": "secret"}]},
                },
                "post": {
                    "verb": "POST",
                    "uris": ["/submit"],
                    "client": {"message": {"location": "body", "name": ""}},
                },
            }
        )
        toml_cfg = (
            'name = "tomlprof"\n'
            '[post]\nverb = "POST"\nuris = ["/up"]\n'
            '[post.client.message]\nlocation = "cookie"\nname = "sid"\n'
            '[[post.client.transforms]]\naction = "netbios"\nvalue = ""\n'
        )
        fake_json_resp = MagicMock(Success=True, Content=json_cfg.encode("utf-8"), Error="")
        fake_toml_resp = MagicMock(Success=True, Content=toml_cfg.encode("utf-8-sig"), Error="")

        with patch.object(builder, "SendMythicRPCFileGetContent", new=AsyncMock(side_effect=[fake_json_resp, fake_toml_resp])):
            resolved_json = asyncio.run(builder._resolve_httpx_raw_config({"raw_c2_config": "file-json"}))
            resolved_toml = asyncio.run(builder._resolve_httpx_raw_config({"raw_c2_config": "file-toml"}))

        rendered_json = builder._render_httpx_profile_config(
            {
                "callback_domains": ["https://a.example", "https://b.example"],
                "domain_rotation": "round-robin",
                "failover_threshold": 3,
                "raw_c2_config": resolved_json,
            }
        )
        assert "internal sealed class HttpxProfileConfig" in rendered_json
        assert 'DomainRotation = "round-robin",' in rendered_json
        assert 'Domain = "https://b.example"' in rendered_json
        assert 'new HttpxTransformStep("base64url", "")' in rendered_json
        assert 'new HttpxTransformStep("xor", "secret")' in rendered_json

        rendered_toml = builder._render_httpx_profile_config(
            {"callback_domains": ["https://a.example"], "raw_c2_config": resolved_toml}
        )
        assert 'MessageLocation = "cookie"' in rendered_toml
        assert 'MessageName = "sid"' in rendered_toml

    def test_render_httpx_profile_config_validation_errors(self):
        with pytest.raises(ValueError, match="callback_domains"):
            builder._render_httpx_profile_config({"raw_c2_config": {"name": "x", "post": {"uris": ["/a"]}}})
        with pytest.raises(ValueError, match="name"):
            builder._render_httpx_profile_config({"callback_domains": ["https://a"], "raw_c2_config": {"post": {"uris": ["/a"]}}})
        with pytest.raises(ValueError, match="message name"):
            builder._render_httpx_profile_config(
                {
                    "callback_domains": ["https://a"],
                    "raw_c2_config": {"name": "x", "get": {"uris": ["/a"], "client": {"message": {"location": "cookie"}}}},
                }
            )
        with pytest.raises(ValueError, match="xor"):
            builder._render_httpx_profile_config(
                {
                    "callback_domains": ["https://a"],
                    "raw_c2_config": {
                        "name": "x",
                        "post": {"uris": ["/a"], "client": {"transforms": [{"action": "xor", "value": ""}]}},
                    },
                }
            )
        with pytest.raises(ValueError, match="Failed to fetch"):
            fail_resp = MagicMock(Success=False, Content=b"", Error="missing")
            with patch.object(builder, "SendMythicRPCFileGetContent", new=AsyncMock(return_value=fail_resp)):
                asyncio.run(builder._resolve_httpx_raw_config({"raw_c2_config": "bad-id"}))

    def test_render_dns_profile_config_clamps_defaults_and_validates(self):
        rendered = builder._render_dns_profile_config(
            {
                "domains": ["dns.example.com."],
                "dns_server": "127.0.0.1:5353",
                "record_type": "txt",
                "domain_rotation": "random",
                "failover_threshold": 4,
                "max_query_length": 255,
                "max_subdomain_length": 64,
            }
        )
        assert "internal sealed class DnsProfileConfig" in rendered
        assert 'Domains = ["dns.example.com"],' in rendered
        assert 'DnsServer = "127.0.0.1:5353",' in rendered
        assert 'RecordType = "TXT",' in rendered
        assert 'DomainRotation = "random",' in rendered
        assert "FailoverThreshold = 4," in rendered
        assert "MaxQueryLength = 254," in rendered
        assert "MaxSubdomainLength = 63," in rendered

        with pytest.raises(ValueError, match="record_type"):
            builder._render_dns_profile_config({"domains": ["a.com"], "record_type": "MX"})
        with pytest.raises(ValueError, match="too long"):
            builder._render_dns_profile_config({"domains": ["a" * 240], "max_query_length": 254})

    def test_render_tcp_profile_config_and_validation(self):
        rendered = builder._render_tcp_profile_config({"port": "44444", "localhost_only": "T"})
        assert "internal sealed class TcpProfileConfig" in rendered
        assert "Port = 44444," in rendered
        assert "LocalhostOnly = true," in rendered

        with pytest.raises(ValueError, match="port"):
            builder._render_tcp_profile_config({"port": 0})

    def test_render_agent_config_generates_typed_build_config(self):
        params = {
            "AESPSK": {"enc_key": "abc123=="},
            "callback_interval": "15",
            "callback_jitter": "20",
            "killdate": "2030-01-01",
            "sleep": "SHOULD_BE_IGNORED",
            "uuid": "SHOULD_BE_IGNORED",
        }
        rendered, has_aes = builder._render_agent_config("test-uuid", params)
        assert has_aes is True
        assert "namespace Agent.Config" in rendered
        assert "internal sealed class AgentBuildConfig" in rendered
        assert 'Uuid = "test-uuid",' in rendered
        assert 'Psk = "abc123==",' in rendered
        assert "Sleep = 15," in rendered
        assert "Jitter = 20," in rendered
        assert 'KillDate = "2030-01-01",' in rendered
        assert "SHOULD_BE_IGNORED" not in rendered

    def test_render_agent_config_defaults_without_aes(self):
        rendered, has_aes = builder._render_agent_config("u-1", {})
        assert has_aes is False
        assert 'Psk = "",' in rendered
        assert "Sleep = 60," in rendered
        assert "Jitter = 10," in rendered
        assert 'KillDate = "",' in rendered

    @pytest.mark.parametrize("bad_jitter", ["-1", "101", "fast"])
    def test_render_agent_config_rejects_invalid_jitter(self, bad_jitter):
        with pytest.raises(ValueError, match="callback_jitter"):
            builder._render_agent_config("u-1", {"callback_jitter": bad_jitter})


class TestProjectAndFileHelpers:
    def test_add_project_references_deduplicates_and_preserves_comments(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)
        csproj = code_dir / "AthenaCore" / "AthenaCore.csproj"

        builder._add_project_references(
            str(csproj),
            [
                "Agent.Models/Agent.Models.csproj",
                "Agent.Profiles.Http/Agent.Profiles.Http.csproj",
                "Agent.Profiles.Http/Agent.Profiles.Http.csproj",
                "whoami/whoami.csproj",
            ],
        )

        text = csproj.read_text(encoding="utf-8")
        assert "<!-- Preserve this comment -->" in text
        root = ET.fromstring(text)
        includes = [el.get("Include") for el in root.iter("ProjectReference")]
        assert includes == [
            r"..\Agent.Models\Agent.Models.csproj",
            r"..\Agent.Profiles.Http\Agent.Profiles.Http.csproj",
            r"..\whoami\whoami.csproj",
        ]

    def test_add_project_references_ignores_conditional_references(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)
        csproj = code_dir / "AthenaCore" / "AthenaCore.csproj"
        csproj.write_text(
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
            "  <ItemGroup Condition=\"'$(LinuxTest)' == 'True'\">\n"
            "    <ProjectReference Include=\"..\\Agent.Profiles.Http\\Agent.Profiles.Http.csproj\" />\n"
            "  </ItemGroup>\n"
            "</Project>\n",
            encoding="utf-8",
        )

        builder._add_project_references(str(csproj), ["Agent.Profiles.Http/Agent.Profiles.Http.csproj"])

        root = ET.fromstring(csproj.read_text(encoding="utf-8"))
        includes = [el.get("Include") for el in root.iter("ProjectReference")]
        assert includes == [
            r"..\Agent.Profiles.Http\Agent.Profiles.Http.csproj",
            r"..\Agent.Profiles.Http\Agent.Profiles.Http.csproj",
        ]

    def test_seed_names_are_pronounceable_unique_and_deterministic(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)
        build_utils = pathlib.Path(builder.__file__).resolve().parents[2] / "agent_code" / "build_utils.py"

        def run(seed: str) -> dict:
            out = subprocess.run(
                [sys.executable, str(build_utils), "names", str(code_dir), seed],
                capture_output=True, text=True, check=True,
            )
            return json.loads(out.stdout.strip().splitlines()[-1])

        names = run("11111111-2222-3333-4444-555555555555")
        assert names == run("11111111-2222-3333-4444-555555555555")
        assert names != run("99999999-8888-7777-6666-555555555555")
        assert len(set(names.values())) == len(names)
        for name in names.values():
            assert re.fullmatch(r"[A-Z][a-z]+", name), name
        assert (code_dir / "SeedNames.props").exists()

    def test_add_trimmer_root_assemblies_deduplicates_and_preserves_comments(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)
        csproj = code_dir / "AthenaCore" / "AthenaCore.csproj"

        builder._add_trimmer_root_assemblies(
            str(csproj),
            ["Agent.Profiles.Http", "whoami", "whoami", "WHOAMI", "ds"],
        )
        builder._add_trimmer_root_assemblies(str(csproj), ["Agent.Profiles.Http", "ls"])

        text = csproj.read_text(encoding="utf-8")
        assert "<!-- Preserve this comment -->" in text
        root = ET.fromstring(text)
        includes = [el.get("Include") for el in root.iter("TrimmerRootAssembly")]
        assert includes == ["Agent.Profiles.Http", "whoami", "ds", "ls"]

    def test_resolve_command_project_prefers_os_specific(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)

        linux_csproj, linux_asm = builder._resolve_command_project(
            str(code_dir), "inject-shellcode", "Linux"
        )
        assert linux_asm == "inject-shellcode-linux"
        assert linux_csproj == os.path.join("inject-shellcode-linux", "inject-shellcode-linux.csproj")

        win_csproj, win_asm = builder._resolve_command_project(
            str(code_dir), "inject-shellcode", "Windows"
        )
        assert win_asm == "inject-shellcode"
        assert win_csproj == os.path.join("inject-shellcode", "inject-shellcode.csproj")

        with pytest.raises(FileNotFoundError, match="nonexistent"):
            builder._resolve_command_project(str(code_dir), "nonexistent", "Windows")

    def test_create_zip_archive_compression_modes(self, tmp_path: pathlib.Path):
        src = tmp_path / "src"
        (src / "empty_dir").mkdir(parents=True)
        (src / "agent.bin").write_bytes(b"A" * 1024)

        stored_zip = tmp_path / "stored.zip"
        deflated_zip = tmp_path / "deflated.zip"
        builder._create_zip_archive(str(src), str(stored_zip), compress=False)
        builder._create_zip_archive(str(src), str(deflated_zip), compress=True)

        with zipfile.ZipFile(stored_zip) as zf:
            assert zf.getinfo("agent.bin").compress_type == zipfile.ZIP_STORED
            assert "empty_dir/" in zf.namelist()
        with zipfile.ZipFile(deflated_zip) as zf:
            assert zf.getinfo("agent.bin").compress_type == zipfile.ZIP_DEFLATED

    def test_format_step_error_prioritizes_error_lines(self):
        stdout = "Restore complete\nProgram.cs(10,5): error CS1002: ; expected\nBuild FAILED."
        assert builder._format_step_error(stdout, "") == "Program.cs(10,5): error CS1002: ; expected"
        assert builder._format_step_error("", "") == "Build command failed with no output."


class TestValidationAndRid:
    @pytest.mark.parametrize(
        ("selected_os", "arch", "expected_rid"),
        [
            ("Windows", "x64", "win-x64"),
            ("Windows", "x86", "win-x86"),
            ("Windows", "arm64", "win-arm64"),
            ("Linux", "musl-x64", "linux-musl-x64"),
            ("Linux", "arm", "linux-arm"),
            ("macOS", "arm64", "osx-arm64"),
        ],
    )
    def test_valid_rids(self, selected_os: str, arch: str, expected_rid: str):
        agent = _make_builder(selected_os=selected_os, params={"arch": arch})
        assert agent._resolve_rid() == expected_rid

    @pytest.mark.parametrize(
        ("selected_os", "arch"),
        [
            ("macOS", "x86"),
            ("macOS", "musl-x64"),
            ("Windows", "musl-x64"),
            ("Linux", "x86"),
            ("Solaris", "x64"),
        ],
    )
    def test_invalid_rids_fail_fast(self, selected_os: str, arch: str):
        agent = _make_builder(selected_os=selected_os, params={"arch": arch})
        with pytest.raises(ValueError):
            agent._validate_build_options()

    @pytest.mark.parametrize(
        ("selected_os", "params", "c2_profiles", "expected_error"),
        [
            ("Windows", {"output-type": "app bundle"}, None, "App Bundles are only supported on macOS"),
            ("Linux", {"output-type": "windows service"}, None, "Windows Service output is only supported on Windows"),
            ("Windows", {"output-type": "windows service", "obfuscate": True}, None, "Windows service obfuscation"),
            ("Windows", {"obfuscate": True, "configuration": "Debug"}, None, "Release"),
            ("Windows", {"trimmed": True, "self-contained": False}, None, "self-contained"),
            ("Windows", {}, [], "At least one C2 profile"),
            ("Windows", {"assemblyname": "../evil"}, None, "Invalid assemblyname"),
            ("Windows", {"assemblyname": ".."}, None, "Invalid assemblyname"),
        ],
    )
    def test_invalid_build_option_combinations(
        self,
        selected_os: str,
        params: dict,
        c2_profiles: list | None,
        expected_error: str,
    ):
        agent = _make_builder(selected_os=selected_os, params=params, c2_profiles=c2_profiles)
        with pytest.raises(ValueError, match=expected_error):
            agent._validate_build_options()

    def test_blank_assembly_name_generates_valid_random_name(self):
        agent = _make_builder(params={"assemblyname": "   "})
        name = agent._resolve_assembly_name()
        assert len(name) == builder.RANDOM_ASSEMBLY_NAME_LENGTH
        assert builder.ASSEMBLY_NAME_PATTERN.fullmatch(name)

    def test_payload_type_metadata_for_mythic_4(self):
        assert "wrapped_payloads" not in builder.athena.__dict__
        assert builder.athena.description == "A cross platform .NET compatible agent."

    @pytest.mark.parametrize(
        ("arch", "expected_arch"),
        [
            ("x64", "x64"),
            ("x86", "x86"),
            ("arm", "arm"),
            ("arm64", "arm64"),
            ("musl-x64", "x64"),
        ],
    )
    def test_resolve_build_metadata(self, arch: str, expected_arch: str):
        agent = _make_builder(params={"arch": arch})
        meta = agent._resolve_build_metadata()
        assert meta.to_json() == {"architecture": expected_arch, "format": "zip"}


class TestBuildEndToEnd:
    def test_standard_windows_build_skips_models_and_updates_commands(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)
        agent = _make_builder(
            selected_os="Windows",
            params={"assemblyname": "AthenaWin", "obfuscate": False},
            commands=["whoami", "ds"],
            agent_code_path=code_dir,
        )

        dotnet_calls: list[list[str]] = []

        async def fake_run_dotnet(args: list[str], cwd: str, timeout: float = 600):
            dotnet_calls.append(args)
            # Verify bin/obj/Tests were excluded during staging
            assert not (pathlib.Path(cwd) / "AthenaCore" / "bin").exists()
            assert not (pathlib.Path(cwd) / "AthenaCore" / "obj").exists()
            assert not (pathlib.Path(cwd) / "Tests").exists()
            # Verify generated profile & agent configs were written while static sources stayed untouched
            http_cfg = (pathlib.Path(cwd) / "Agent.Profiles.Http" / "HttpProfileConfig.cs").read_text(encoding="utf-8")
            assert 'CallbackHost = "https://example.com",' in http_cfg
            assert "CallbackPort = 443," in http_cfg
            http_src = (pathlib.Path(cwd) / "Agent.Profiles.Http" / "HttpProfile.cs").read_text(encoding="utf-8")
            assert http_src == "// static profile implementation\n"
            agent_cfg = (pathlib.Path(cwd) / "AthenaCore" / "Config" / "AgentBuildConfig.cs").read_text(encoding="utf-8")
            assert 'Uuid = "11111111-2222-3333-4444-555555555555",' in agent_cfg
            agent_src = (pathlib.Path(cwd) / "AthenaCore" / "Config" / "AgentConfig.cs").read_text(encoding="utf-8")
            assert agent_src == "// static agent config implementation\n"
            csproj_root = ET.fromstring((pathlib.Path(cwd) / "AthenaCore" / "AthenaCore.csproj").read_text(encoding="utf-8"))
            trimmer_roots = [el.get("Include") for el in csproj_root.iter("TrimmerRootAssembly")]
            assert trimmer_roots == ["Agent.Models"]
            proj_refs = {
                el.get("Include"): el.get("Aliases")
                for el in csproj_root.iter("ProjectReference")
            }
            assert proj_refs.get(r"..\whoami\whoami.csproj") == "cmd_whoami"
            assert proj_refs.get(r"..\ds\ds.csproj") == "cmd_ds"
            baked_modules = (pathlib.Path(cwd) / "AthenaCore" / "Config" / "BakedModules.cs").read_text(encoding="utf-8")
            assert "extern alias cmd_whoami;" in baked_modules
            assert "extern alias cmd_ds;" in baked_modules
            assert "new Agent.Profiles.HttpProfile(config, crypto, logger, messageManager)" in baked_modules
            assert '["whoami"] = (mm, cfg, log, tok, spw, py) => new cmd_whoami::Agent.Plugin(mm, cfg, log, tok, spw, py),' in baked_modules
            assert "/p:IncludePython=False" in args
            assert "/p:EventSourceSupport=false" in args
            assert "/p:MetricsSupport=false" in args
            assert "/p:MetadataUpdaterSupport=false" in args
            assert "/p:HttpActivityPropagationSupport=false" in args
            assert "/p:DebuggerSupport=false" in args
            assert "/p:AutoreleasePoolSupport=false" in args
            out_idx = args.index("-o") + 1
            out_dir = pathlib.Path(args[out_idx])
            out_dir.mkdir(parents=True, exist_ok=True)
            (out_dir / "AthenaWin.exe").write_bytes(b"MZ_FAKE_BINARY")
            return 0, "Publish succeeded", ""

        step_updates: list[tuple[str, bool]] = []

        async def fake_step(msg):
            step_updates.append((msg.StepName, msg.StepSuccess))

        with (
            patch.object(agent, "_run_dotnet", side_effect=fake_run_dotnet),
            patch.object(builder, "SendMythicRPCPayloadUpdatebuildStep", side_effect=fake_step),
            patch.object(builder, "_patch_win_exe_subsystem") as mock_patch_pe,
        ):
            resp = asyncio.run(agent.build())

        assert resp.status == BuildStatus.Success
        assert resp.build_metadata.to_json() == {"architecture": "x64", "format": "zip"}
        assert len(dotnet_calls) == 1
        assert dotnet_calls[0][0] == "publish"
        assert "AthenaWin" in resp.build_message
        assert "win-x64" in resp.build_message
        assert "ds-query" in resp.updated_command_list
        assert "ds-connect" in resp.updated_command_list
        mock_patch_pe.assert_called_once()
        assert [name for name, ok in step_updates if ok] == [
            "Gather Files",
            "Configure C2 Profiles",
            "Configure Agent",
            "Add Tasks",
            "Obfuscate",
            "Compile",
            "Zip",
        ]

    def test_release_obfuscated_build_seeds_names_and_publishes_once(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)
        agent = _make_builder(
            selected_os="Linux",
            params={"assemblyname": "   ", "obfuscate": True, "configuration": "Release"},
            agent_code_path=code_dir,
        )
        seed_names = {
            "AthenaCore": "QEntryAthenaCore",
            "Agent.Models": "QModelsAssembly",
            "Agent.Managers.Reflection": "QReflectionAssembly",
            "Agent.Managers.Python": "QPythonAssembly",
            "Agent.Managers.Linux": "QLinuxAssembly",
            "Agent.Crypto.None": "QCryptoAssembly",
            "Agent.Profiles.Http": "QHttpAssembly",
            "whoami": "QWhoamiAssembly",
        }

        process_calls: list[list[str]] = []
        dotnet_calls: list[list[str]] = []

        async def fake_run_process(cmd: list[str], cwd: str, timeout: float = 600):
            process_calls.append(cmd)
            return 0, json.dumps(seed_names, sort_keys=True), ""

        async def fake_run_dotnet(args: list[str], cwd: str, timeout: float = 600):
            dotnet_calls.append(args)
            csproj_root = ET.fromstring((pathlib.Path(cwd) / "AthenaCore" / "AthenaCore.csproj").read_text(encoding="utf-8"))
            trimmer_roots = [el.get("Include") for el in csproj_root.iter("TrimmerRootAssembly")]
            assert trimmer_roots == ["QModelsAssembly"]
            build_info = (pathlib.Path(cwd) / "Agent.Models" / "AgentBuildInfo.cs").read_text(encoding="utf-8")
            assert '["Http"] = "QHttpAssembly",' in build_info
            assert '["whoami"] = "QWhoamiAssembly",' in build_info
            out_dir = pathlib.Path(args[args.index("-o") + 1])
            out_dir.mkdir(parents=True, exist_ok=True)
            (out_dir / "QEntryAthenaCore.exe").write_bytes(b"MZ_FAKE_BINARY")
            return 0, "ok", ""

        with (
            patch.object(agent, "_run_process", side_effect=fake_run_process),
            patch.object(agent, "_run_dotnet", side_effect=fake_run_dotnet),
            patch.object(builder, "SendMythicRPCPayloadUpdatebuildStep", new=AsyncMock()),
            patch.object(builder, "_patch_win_exe_subsystem"),
        ):
            resp = asyncio.run(agent.build())

        assert resp.status == BuildStatus.Success
        assert process_calls[0][1:3] == ["build_utils.py", "names"]
        assert process_calls[0][4] == "11111111-2222-3333-4444-555555555555"
        # Names are generated in the staged copy of the source, not the original agent_code tree.
        assert pathlib.Path(process_calls[0][3]) != code_dir
        assert process_calls[0][3].endswith("11111111-2222-3333-4444-555555555555")
        assert [call[0] for call in dotnet_calls] == ["publish"]
        publish_args = dotnet_calls[0]
        assert "/p:Obfuscate=True" in publish_args
        assert "/p:RandomName=QEntryAthenaCore" in publish_args
        assert "/p:ObfuscateSeed=11111111-2222-3333-4444-555555555555" in publish_args
        obfuscate_arg = next(arg for arg in publish_args if arg.startswith("/p:ObfuscateAssemblies="))
        assert obfuscate_arg == (
            "/p:ObfuscateAssemblies=QEntryAthenaCore%3BQModelsAssembly%3BQReflectionAssembly"
            "%3BQLinuxAssembly%3BQCryptoAssembly%3BQHttpAssembly%3BQWhoamiAssembly"
        )
        assert "obfuscated" in resp.build_message

    def test_release_obfuscated_build_with_custom_assembly_name_uses_custom_entry_name(
        self, tmp_path: pathlib.Path
    ):
        code_dir = _create_fake_agent_code(tmp_path)
        agent = _make_builder(
            selected_os="Linux",
            params={"assemblyname": "CustomEntry", "obfuscate": True, "configuration": "Release"},
            agent_code_path=code_dir,
        )
        seed_names = {
            "AthenaCore": "QEntryAthenaCore",
            "Agent.Models": "QModelsAssembly",
            "Agent.Managers.Reflection": "QReflectionAssembly",
            "Agent.Managers.Python": "QPythonAssembly",
            "Agent.Managers.Linux": "QLinuxAssembly",
            "Agent.Crypto.None": "QCryptoAssembly",
            "Agent.Profiles.Http": "QHttpAssembly",
            "whoami": "QWhoamiAssembly",
        }
        dotnet_calls: list[list[str]] = []

        async def fake_run_process(cmd: list[str], cwd: str, timeout: float = 600):
            return 0, json.dumps(seed_names, sort_keys=True), ""

        async def fake_run_dotnet(args: list[str], cwd: str, timeout: float = 600):
            dotnet_calls.append(args)
            out_dir = pathlib.Path(args[args.index("-o") + 1])
            out_dir.mkdir(parents=True, exist_ok=True)
            (out_dir / "CustomEntry").write_bytes(b"\x7fELF")
            return 0, "ok", ""

        with (
            patch.object(agent, "_run_process", side_effect=fake_run_process),
            patch.object(agent, "_run_dotnet", side_effect=fake_run_dotnet),
            patch.object(builder, "SendMythicRPCPayloadUpdatebuildStep", new=AsyncMock()),
        ):
            resp = asyncio.run(agent.build())

        assert resp.status == BuildStatus.Success
        publish_args = dotnet_calls[0]
        assert "/p:RandomName=CustomEntry" in publish_args
        obfuscate_arg = next(arg for arg in publish_args if arg.startswith("/p:ObfuscateAssemblies="))
        assert obfuscate_arg.startswith("/p:ObfuscateAssemblies=CustomEntry%3BQModelsAssembly")

    def test_python_command_enables_include_python_and_obfuscates_python_manager(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)
        agent = _make_builder(
            selected_os="Linux",
            params={"assemblyname": "PyAgent", "obfuscate": True, "configuration": "Release"},
            commands=["whoami", "python-exec"],
            agent_code_path=code_dir,
        )
        seed_names = {
            "AthenaCore": "QEntryAthenaCore",
            "Agent.Models": "QModelsAssembly",
            "Agent.Managers.Reflection": "QReflectionAssembly",
            "Agent.Managers.Python": "QPythonAssembly",
            "Agent.Managers.Linux": "QLinuxAssembly",
            "Agent.Crypto.None": "QCryptoAssembly",
            "Agent.Profiles.Http": "QHttpAssembly",
            "whoami": "QWhoamiAssembly",
            "python-exec": "QPyExecAssembly",
        }
        dotnet_calls: list[list[str]] = []

        async def fake_run_process(cmd: list[str], cwd: str, timeout: float = 600):
            return 0, json.dumps(seed_names, sort_keys=True), ""

        async def fake_run_dotnet(args: list[str], cwd: str, timeout: float = 600):
            dotnet_calls.append(args)
            out_dir = pathlib.Path(args[args.index("-o") + 1])
            out_dir.mkdir(parents=True, exist_ok=True)
            (out_dir / "PyAgent").write_bytes(b"\x7fELF")
            return 0, "ok", ""

        with (
            patch.object(agent, "_run_process", side_effect=fake_run_process),
            patch.object(agent, "_run_dotnet", side_effect=fake_run_dotnet),
            patch.object(builder, "SendMythicRPCPayloadUpdatebuildStep", new=AsyncMock()),
        ):
            resp = asyncio.run(agent.build())

        assert resp.status == BuildStatus.Success
        publish_args = dotnet_calls[0]
        assert "/p:IncludePython=True" in publish_args
        obfuscate_arg = next(arg for arg in publish_args if arg.startswith("/p:ObfuscateAssemblies="))
        assert "QPythonAssembly" in obfuscate_arg
        assert "QPyExecAssembly" in obfuscate_arg

    def test_macos_and_debug_preserve_platform_and_debugger_switches(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)
        agent = _make_builder(
            selected_os="macOS",
            params={"assemblyname": "MacDbg", "configuration": "Debug"},
            agent_code_path=code_dir,
        )
        dotnet_calls: list[list[str]] = []

        async def fake_run_dotnet(args: list[str], cwd: str, timeout: float = 600):
            dotnet_calls.append(args)
            out_dir = pathlib.Path(args[args.index("-o") + 1])
            out_dir.mkdir(parents=True, exist_ok=True)
            (out_dir / "MacDbg").write_bytes(b"MACHO")
            return 0, "ok", ""

        with (
            patch.object(agent, "_run_dotnet", side_effect=fake_run_dotnet),
            patch.object(builder, "SendMythicRPCPayloadUpdatebuildStep", new=AsyncMock()),
        ):
            resp = asyncio.run(agent.build())

        assert resp.status == BuildStatus.Success
        publish_args = dotnet_calls[0]
        assert "/p:DebuggerSupport=false" not in publish_args
        assert "/p:AutoreleasePoolSupport=false" not in publish_args

    def test_unobfuscated_build_passes_no_obfuscation_properties(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)
        agent = _make_builder(selected_os="Windows", agent_code_path=code_dir)
        dotnet_calls: list[list[str]] = []

        async def fake_run_dotnet(args: list[str], cwd: str, timeout: float = 600):
            dotnet_calls.append(args)
            out_dir = pathlib.Path(args[args.index("-o") + 1])
            out_dir.mkdir(parents=True, exist_ok=True)
            (out_dir / "TestAgent.exe").write_bytes(b"MZ_FAKE_BINARY")
            return 0, "ok", ""

        with (
            patch.object(agent, "_run_dotnet", side_effect=fake_run_dotnet),
            patch.object(agent, "_run_process", new=AsyncMock()) as run_process,
            patch.object(builder, "SendMythicRPCPayloadUpdatebuildStep", new=AsyncMock()),
            patch.object(builder, "_patch_win_exe_subsystem"),
        ):
            resp = asyncio.run(agent.build())

        assert resp.status == BuildStatus.Success
        run_process.assert_not_called()
        publish_args = dotnet_calls[0]
        assert "/p:Obfuscate=False" in publish_args
        assert not any(arg.startswith(("/p:ObfuscateSeed", "/p:ObfuscateAssemblies")) for arg in publish_args)

    def test_source_export_updates_all_steps_and_excludes_ignored(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)
        agent = _make_builder(
            selected_os="Linux",
            params={"output-type": "source"},
            agent_code_path=code_dir,
        )
        steps: list[str] = []

        async def fake_step(msg):
            steps.append(msg.StepName)

        with patch.object(builder, "SendMythicRPCPayloadUpdatebuildStep", side_effect=fake_step):
            resp = asyncio.run(agent.build())

        assert resp.status == BuildStatus.Success
        assert resp.build_metadata.to_json() == {"architecture": "x64", "format": "zip"}
        assert steps == [
            "Gather Files",
            "Configure C2 Profiles",
            "Configure Agent",
            "Add Tasks",
            "Obfuscate",
            "Compile",
            "Zip",
        ]
        zip_path = tmp_path / "exported.zip"
        zip_path.write_bytes(resp.payload)
        with zipfile.ZipFile(zip_path) as zf:
            names = zf.namelist()
            assert any("AthenaCore/AthenaCore.csproj" in n for n in names)
            assert not any("/bin/" in n or "/obj/" in n or n.startswith("Tests/") for n in names)

    def test_macos_app_bundle_build(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)
        agent = _make_builder(
            selected_os="macOS",
            params={"assemblyname": "MyApp", "output-type": "app bundle"},
            agent_code_path=code_dir,
        )

        async def fake_run_dotnet(args: list[str], cwd: str, timeout: float = 600):
            out_dir = pathlib.Path(args[args.index("-o") + 1])
            out_dir.mkdir(parents=True, exist_ok=True)
            (out_dir / "MyApp").write_bytes(b"MACHO")
            return 0, "ok", ""

        with (
            patch.object(agent, "_run_dotnet", side_effect=fake_run_dotnet),
            patch.object(builder, "SendMythicRPCPayloadUpdatebuildStep", new=AsyncMock()),
        ):
            resp = asyncio.run(agent.build())

        assert resp.status == BuildStatus.Success
        zip_path = tmp_path / "mac.zip"
        zip_path.write_bytes(resp.payload)
        with zipfile.ZipFile(zip_path) as zf:
            names = set(zf.namelist())
            assert "MyApp.app/Contents/MacOS/MyApp" in names
            assert "MyApp.app/Contents/Info.plist" in names
            assert "MyApp" not in names

    def test_compile_failure_reports_error_snippet_in_step(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)
        agent = _make_builder(selected_os="Linux", agent_code_path=code_dir)
        step_messages: list[tuple[str, str, bool]] = []

        async def fake_step(msg):
            step_messages.append((msg.StepName, msg.StepStdout, msg.StepSuccess))

        async def fake_run_dotnet(args: list[str], cwd: str, timeout: float = 600):
            return 1, "AthenaCore.cs(5,1): error CS0103: The name 'foo' does not exist", ""

        with (
            patch.object(agent, "_run_dotnet", side_effect=fake_run_dotnet),
            patch.object(builder, "SendMythicRPCPayloadUpdatebuildStep", side_effect=fake_step),
        ):
            resp = asyncio.run(agent.build())

        assert resp.status == BuildStatus.Error
        assert "CS0103" in resp.build_stderr
        compile_step = [s for s in step_messages if s[0] == "Compile"][0]
        assert compile_step[2] is False
        assert "CS0103" in compile_step[1]

    def test_validation_error_returns_clean_failure_without_running_dotnet(self):
        agent = _make_builder(selected_os="macOS", params={"arch": "x86"})
        with patch.object(agent, "_run_dotnet", new=AsyncMock()) as mock_dotnet:
            resp = asyncio.run(agent.build())

        assert resp.status == BuildStatus.Error
        assert "not supported on macOS" in resp.build_message
        mock_dotnet.assert_not_called()

    def test_run_dotnet_timeout_kills_process(self):
        agent = _make_builder()
        fake_proc = MagicMock()
        fake_proc.kill = MagicMock()
        fake_proc.wait = AsyncMock()

        async def slow_communicate():
            await asyncio.sleep(5)
            return b"", b""

        fake_proc.communicate = slow_communicate

        with patch.object(asyncio, "create_subprocess_exec", new=AsyncMock(return_value=fake_proc)):
            with pytest.raises(TimeoutError, match="timed out"):
                asyncio.run(agent._run_dotnet(["--version"], cwd=".", timeout=0.01))

        fake_proc.kill.assert_called_once()
        fake_proc.wait.assert_awaited_once()

    def test_build_supports_httpx_dns_tcp_and_expands_tcp_commands(self, tmp_path: pathlib.Path):
        code_dir = _create_fake_agent_code(tmp_path)
        raw_httpx = json.dumps({"name": "p1", "post": {"verb": "POST", "uris": ["/u"]}})
        agent = _make_builder(
            selected_os="Linux",
            params={"assemblyname": "MultiC2", "obfuscate": False},
            c2_profiles=[
                ("httpx", {"callback_domains": ["https://c2.example"], "raw_c2_config": raw_httpx}),
                ("dns", {"domains": ["d.example"], "record_type": "TXT"}),
                ("tcp", {"port": 41234, "localhost_only": True}),
            ],
            commands=["tcp"],
            agent_code_path=code_dir,
        )

        async def fake_run_dotnet(args: list[str], cwd: str, timeout: float = 600):
            baked = (pathlib.Path(cwd) / "AthenaCore" / "Config" / "BakedModules.cs").read_text(encoding="utf-8")
            assert "new Agent.Profiles.HttpxProfile(config, crypto, logger, messageManager)" in baked
            assert "new Agent.Profiles.DnsProfile(config, crypto, logger, messageManager)" in baked
            assert "new Agent.Profiles.TcpProfile(config, crypto, logger, messageManager)" in baked
            assert "extern alias cmd_tcp;" in baked
            out_dir = pathlib.Path(args[args.index("-o") + 1])
            out_dir.mkdir(parents=True, exist_ok=True)
            (out_dir / "MultiC2").write_bytes(b"\x7fELF")
            return 0, "ok", ""

        with (
            patch.object(agent, "_run_dotnet", side_effect=fake_run_dotnet),
            patch.object(builder, "SendMythicRPCPayloadUpdatebuildStep", new=AsyncMock()),
        ):
            resp = asyncio.run(agent.build())

        assert resp.status == BuildStatus.Success
        for subcmd in ("tcp-link", "tcp-unlink", "tcp-list"):
            assert subcmd in resp.updated_command_list

    def test_release_obfuscated_build_with_none_assemblyname_uses_seed_name(
        self, tmp_path: pathlib.Path
    ):
        code_dir = _create_fake_agent_code(tmp_path)
        agent = _make_builder(
            selected_os="Linux",
            params={"assemblyname": None, "obfuscate": True, "configuration": "Release"},
            agent_code_path=code_dir,
        )
        seed_names = {
            "AthenaCore": "QEntrySeeded",
            "Agent.Models": "QModelsAssembly",
            "Agent.Managers.Reflection": "QReflectionAssembly",
            "Agent.Managers.Python": "QPythonAssembly",
            "Agent.Managers.Linux": "QLinuxAssembly",
            "Agent.Crypto.None": "QCryptoAssembly",
            "Agent.Profiles.Http": "QHttpAssembly",
            "whoami": "QWhoamiAssembly",
        }
        dotnet_calls: list[list[str]] = []

        async def fake_run_process(cmd: list[str], cwd: str, timeout: float = 600):
            return 0, json.dumps(seed_names, sort_keys=True), ""

        async def fake_run_dotnet(args: list[str], cwd: str, timeout: float = 600):
            dotnet_calls.append(args)
            out_dir = pathlib.Path(args[args.index("-o") + 1])
            out_dir.mkdir(parents=True, exist_ok=True)
            (out_dir / "QEntrySeeded").write_bytes(b"\x7fELF")
            return 0, "ok", ""

        with (
            patch.object(agent, "_run_process", side_effect=fake_run_process),
            patch.object(agent, "_run_dotnet", side_effect=fake_run_dotnet),
            patch.object(builder, "SendMythicRPCPayloadUpdatebuildStep", new=AsyncMock()),
        ):
            resp = asyncio.run(agent.build())

        assert resp.status == BuildStatus.Success
        assert "/p:RandomName=QEntrySeeded" in dotnet_calls[0]

    @pytest.mark.parametrize("bad_name", ["../escaped", "/tmp/overwrite", "..", ".", "a/b", "a\\b", ""])
    def test_create_app_bundle_rejects_invalid_app_name(self, tmp_path: pathlib.Path, bad_name: str):
        exe = tmp_path / "app"
        exe.write_bytes(b"MACHO")
        out_dir = tmp_path / "out"
        out_dir.mkdir()

        with pytest.raises(ValueError, match="Invalid app_name"):
            builder.mac_bundler.create_app_bundle(bad_name, str(exe), str(out_dir))
