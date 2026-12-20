import shlex

from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

DEFAULT_TIMEOUT_SECONDS = 60


def _parse_timeout(raw: str | int) -> int:
    try:
        value = int(raw)
    except (TypeError, ValueError) as exc:
        raise ValueError(f"Invalid timeout '{raw}': expected a positive integer.") from exc
    if value <= 0:
        raise ValueError(f"Invalid timeout '{raw}': expected a positive integer.")
    return value


def _parse_cli_tokens(tokens: list[str]) -> tuple[str, int | None]:
    cidr: str | None = None
    timeout: int | None = None
    positional: list[str] = []

    idx = 0
    while idx < len(tokens):
        token = tokens[idx]
        lower = token.lower()
        if lower in ("-cidr", "--cidr"):
            if idx + 1 >= len(tokens):
                raise ValueError("Missing value for -cidr.")
            cidr = tokens[idx + 1]
            idx += 2
            continue
        if lower.startswith(("-cidr=", "--cidr=")):
            cidr = token.split("=", 1)[1]
            idx += 1
            continue
        if lower in ("-timeout", "--timeout"):
            if idx + 1 >= len(tokens):
                raise ValueError("Missing value for -timeout.")
            timeout = _parse_timeout(tokens[idx + 1])
            idx += 2
            continue
        if lower.startswith(("-timeout=", "--timeout=")):
            timeout = _parse_timeout(token.split("=", 1)[1])
            idx += 1
            continue
        if token.startswith("-"):
            raise ValueError(f"Unknown argument: {token}")
        positional.append(token)
        idx += 1

    if cidr is None and positional:
        cidr = positional.pop(0)
    if timeout is None and positional:
        timeout = _parse_timeout(positional.pop(0))
    if positional:
        raise ValueError(f"Unexpected extra arguments: {' '.join(positional)}")
    if not cidr:
        raise ValueError("Missing required CIDR argument.")

    return cidr, timeout


class ArpScanArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="cidr",
                cli_name="cidr",
                display_name="CIDR",
                type=ParameterType.String,
                default_value="",
                description="The IPv4 CIDR (or single IPv4 address) to scan",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        ui_position=0,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="timeout",
                cli_name="timeout",
                display_name="Timeout",
                type=ParameterType.Number,
                description="The timeout in seconds",
                default_value=DEFAULT_TIMEOUT_SECONDS,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        ui_position=1,
                        group_name="Default",
                    ),
                ],
            ),
        ]

    async def parse_arguments(self):
        source = (self.command_line or "").strip()
        if not source:
            raise ValueError("Missing arguments")
        if source.startswith("{"):
            self.load_args_from_json_string(source)
            return

        cidr, timeout = _parse_cli_tokens(shlex.split(source))
        self.add_arg("cidr", cidr)
        if timeout is not None:
            self.add_arg("timeout", timeout)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class ArpScanCommand(CommandBase):
    cmd = "arp-scan"
    needs_admin = False
    help_cmd = "arp-scan <cidr> [timeout]"
    description = "Perform an ARP scan in your local network."
    version = 1
    author = "@checkymander"
    argument_class = ArpScanArguments
    browser_script = BrowserScript(script_name="arp-scan", author="@checkymander")
    attackmapping = ["T1046"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        cidr = taskData.args.get_arg("cidr")
        timeout = taskData.args.get_arg("timeout")
        display = f"{cidr} (timeout: {timeout}s)" if timeout is not None else str(cidr)
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=display,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return PTTaskProcessResponseMessageResponse(TaskID=task.Task.ID, Success=True)
