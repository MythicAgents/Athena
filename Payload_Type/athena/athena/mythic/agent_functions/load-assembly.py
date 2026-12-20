import base64
import os
import pathlib
import re

from mythic_container import *
from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.cli_parser import parse_cli_arguments
from .athena_utils.mythicrpc_utilities import *

_AGENT_CODE_BIN_PATH = pathlib.Path(__file__).resolve().parents[2] / "agent_code" / "bin"


class LoadAssemblyArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="library",
                type=ParameterType.File,
                description="Custom 3rd party library",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0,
                    )
                ],
            ),
            CommandParameter(
                name="libraryname",
                cli_name="libraryname",
                display_name="Supported Library",
                description="Load a supported 3rd party library directly into the agent",
                type=ParameterType.ChooseOne,
                dynamic_query_function=self.get_libraries,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        ui_position=0,
                        group_name="InternalLib",
                    )
                ],
            ),
        ]

    async def get_libraries(self, inputMsg: PTRPCDynamicQueryFunctionMessage) -> PTRPCDynamicQueryFunctionMessageResponse:
        file_names: list[str] = []
        callbackSearchMessage = MythicRPCCallbackSearchMessage(AgentCallbackID=inputMsg.Callback)
        callback = await SendMythicRPCCallbackSearch(callbackSearchMessage)

        if not callback.Success or not callback.Results:
            return PTRPCDynamicQueryFunctionMessageResponse(
                Success=False,
                Error=callback.Error or "Callback not found",
                Choices=[],
            )

        bin_root = str(_AGENT_CODE_BIN_PATH)
        os_version = self.detect_os(callback.Results[0].Os)
        if os_version in ("windows", "linux", "macos"):
            file_names = self.find_dll_files(os.path.join(bin_root, os_version))

        file_names = sorted(set(file_names + self.find_dll_files(os.path.join(bin_root, "common"))))

        return PTRPCDynamicQueryFunctionMessageResponse(Success=True, Choices=file_names)

    def detect_os(self, version_string):
        version_string = version_string.lower()

        if re.search(r"windows", version_string):
            return "windows"
        elif re.search(r"linux", version_string):
            return "linux"
        elif re.search(r"mac|darwin", version_string):
            return "macos"
        else:
            return "unknown"

    def find_dll_files(self, directory):
        dll_files = []
        if not os.path.isdir(directory):
            return dll_files

        for filename in os.listdir(directory):
            if filename.lower().endswith(".dll"):
                dll_files.append(filename)

        return dll_files

    def _set_parameter_group(self):
        if self.get_arg("libraryname") and not self.get_arg("library"):
            self.parameter_group_name = "InternalLib"

    async def parse_arguments(self):
        parse_cli_arguments(self)
        self._set_parameter_group()

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)
        self._set_parameter_group()


class LoadAssemblyCommand(CommandBase):
    cmd = "load-assembly"
    needs_admin = False
    help_cmd = "load-assembly"
    description = "Load an arbitrary .NET assembly into the AssemblyLoadContext via Assembly.Load."
    version = 1
    author = ""
    argument_class = LoadAssemblyArguments
    attackmapping = ["T1620"]
    browser_script = BrowserScript(script_name="load-assembly", author="@checkymander")
    attributes = CommandAttributes(
        load_only=False,
        builtin=True,
    )

    async def create_go_tasking(self, taskData: MythicCommandBase.PTTaskMessageAllData) -> MythicCommandBase.PTTaskCreateTaskingMessageResponse:
        response = MythicCommandBase.PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
        )

        group_name = taskData.args.get_parameter_group_name()

        if group_name == "InternalLib":
            dll_name = taskData.args.get_arg("libraryname")
            if (
                not dll_name
                or not isinstance(dll_name, str)
                or os.path.basename(dll_name) != dll_name
                or dll_name in (".", "..")
                or "/" in dll_name
                or "\\" in dll_name
            ):
                raise Exception("Invalid library name.")
            common_dll_path = os.path.join(self.agent_code_path, "bin", "common", dll_name)

            os_paths = {
                "windows": os.path.join(self.agent_code_path, "bin", "windows", dll_name),
                "linux": os.path.join(self.agent_code_path, "bin", "linux", dll_name),
                "macos": os.path.join(self.agent_code_path, "bin", "macos", dll_name),
            }
            dll_file_path = os_paths.get(taskData.Payload.OS.lower())

            if not dll_file_path:
                raise Exception(f"This OS is not supported: {taskData.Payload.OS}")

            if os.path.isfile(dll_file_path):
                with open(dll_file_path, "rb") as dll_file:
                    dll_bytes = dll_file.read()
            elif os.path.isfile(common_dll_path):
                with open(common_dll_path, "rb") as dll_file:
                    dll_bytes = dll_file.read()
            else:
                raise Exception("Failed to find the specified DLL file.")

            encoded_bytes = base64.b64encode(dll_bytes).decode()

            taskData.args.add_arg(
                "asm",
                encoded_bytes,
                parameter_group_info=[ParameterGroupInfo(group_name="InternalLib")],
            )
            response.DisplayParams = dll_name
        else:
            encoded_file_contents = await get_mythic_file(taskData.args.get_arg("library"))
            original_file_name = await get_mythic_file_name(taskData.args.get_arg("library"))
            taskData.args.add_arg("asm", encoded_file_contents)
            response.DisplayParams = original_file_name

        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
