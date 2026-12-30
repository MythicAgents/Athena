import json
from urllib.parse import urlsplit

from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments

_ALLOWED_METHODS = ("GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS")
_ALLOWED_SCHEMES = frozenset({"http", "https"})


def _normalize_http_args_dict(data: dict) -> dict:
    normalized = dict(data)
    if "method" in normalized and isinstance(normalized["method"], str):
        normalized["method"] = normalized["method"].strip().upper()
    for field in ("headers", "cookies"):
        if field in normalized and isinstance(normalized[field], dict):
            normalized[field] = json.dumps(normalized[field])
    return normalized


def _validate_and_normalize_json_map(raw: str | None, field_name: str) -> str:
    text = (raw or "").strip()
    if not text:
        return ""
    try:
        parsed = json.loads(text)
    except json.JSONDecodeError as exc:
        raise ValueError(f"Invalid {field_name} JSON: {exc.msg}") from exc
    if not isinstance(parsed, dict):
        raise ValueError(f"Invalid {field_name}: expected a JSON object.")
    return json.dumps({str(k): "" if v is None else str(v) for k, v in parsed.items()})


class HttpRequestArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="url",
                cli_name="url",
                display_name="URL",
                type=ParameterType.String,
                description="Target HTTP or HTTPS URL",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0,
                    )
                ],
            ),
            CommandParameter(
                name="method",
                cli_name="method",
                display_name="Method",
                type=ParameterType.ChooseOne,
                choices=list(_ALLOWED_METHODS),
                default_value="GET",
                description="HTTP request method",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=1,
                    )
                ],
            ),
            CommandParameter(
                name="headers",
                cli_name="headers",
                display_name="Headers (JSON)",
                type=ParameterType.String,
                default_value="",
                description='Optional JSON object of HTTP headers (e.g. {"Authorization": "Bearer ..."})',
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=2,
                    )
                ],
            ),
            CommandParameter(
                name="cookies",
                cli_name="cookies",
                display_name="Cookies (JSON)",
                type=ParameterType.String,
                default_value="",
                description='Optional JSON object of cookies (e.g. {"session": "abc123"})',
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=3,
                    )
                ],
            ),
            CommandParameter(
                name="body",
                cli_name="body",
                display_name="Body",
                type=ParameterType.String,
                default_value="",
                description="Optional UTF-8 request body",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        group_name="Default",
                        ui_position=4,
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        raw = (self.command_line or "").strip()
        if raw.startswith("{"):
            try:
                parsed = json.loads(raw)
            except json.JSONDecodeError as exc:
                raise ValueError(f"Invalid JSON arguments: {exc.msg}") from exc
            if not isinstance(parsed, dict):
                raise ValueError("JSON arguments must be a JSON object.")
            self.load_args_from_dictionary(_normalize_http_args_dict(parsed))
            return
        load_json_arguments(self, require_args=True, usage=HttpRequestCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(_normalize_http_args_dict(dictionary_arguments))


class HttpRequestCommand(CommandBase):
    cmd = "http-request"
    needs_admin = False
    description = "Perform an HTTP/HTTPS request and return the status code and response body."
    help_cmd = 'http-request {"url": "https://example.com", "method": "GET", "headers": "{\\"User-Agent\\": \\"Athena\\"}", "cookies": "", "body": ""}'
    version = 1
    author = "@checkymander"
    argument_class = HttpRequestArguments
    browser_script = BrowserScript(script_name="http-request", author="@checkymander")
    attackmapping = ["T1071.001"]
    attributes = CommandAttributes()

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        url = (taskData.args.get_arg("url") or "").strip()
        if not url:
            raise ValueError("A non-empty URL is required.")
        parts = urlsplit(url)
        if parts.scheme.lower() not in _ALLOWED_SCHEMES or not parts.netloc:
            raise ValueError(f"Invalid URL '{url}': expected an http:// or https:// URL with a host.")

        raw_method = (taskData.args.get_arg("method") or "GET").strip().upper()
        if raw_method not in _ALLOWED_METHODS:
            raise ValueError(
                f"Invalid method '{raw_method}'. Allowed choices: {', '.join(_ALLOWED_METHODS)}."
            )
        taskData.args.set_arg("method", raw_method)

        headers = _validate_and_normalize_json_map(taskData.args.get_arg("headers"), "headers")
        cookies = _validate_and_normalize_json_map(taskData.args.get_arg("cookies"), "cookies")
        taskData.args.set_arg("headers", headers)
        taskData.args.set_arg("cookies", cookies)

        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=f"{raw_method} {url}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
