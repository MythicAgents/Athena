from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *
from datetime import datetime
import base64
import zlib

from .athena_utils.mythicrpc_utilities import create_mythic_artifact
from .athena_utils.param_utilities import load_json_arguments

_MAX_INTERVAL_SECONDS = 4294967


class ScreenshotArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="interval",
                type=ParameterType.Number,
                description="Interval between screenshots in seconds (omit or <= 0 to take a single screenshot).",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                    ),
                ]
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=False)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class ScreenshotCommand(CommandBase):
    cmd = "screenshot"
    needs_admin = False
    help_cmd = "screenshot"
    description = "Tasks Athena to take a screenshot and returns as base64."
    version = 1
    supported_ui_features = []
    is_exit = False
    author = "@tr41nwr3ck"
    attackmapping = ["T1113"]
    argument_class = ScreenshotArguments
    browser_script = BrowserScript(script_name="screenshot", author="@checkymander")
    attributes = CommandAttributes(
        load_only=False,
        builtin=False,
        supported_os=[SupportedOS.Windows],
    )


    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        interval = taskData.args.get_arg("interval")
        if interval is not None:
            if isinstance(interval, bool) or not isinstance(interval, int):
                response.Success = False
                response.Error = "Invalid interval: expected an integer number of seconds."
                return response
            if interval > _MAX_INTERVAL_SECONDS:
                response.Success = False
                response.Error = f"Invalid interval: must be <= {_MAX_INTERVAL_SECONDS} seconds."
                return response
        return response


    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        if isinstance(response, dict) and "message" in response:
            user_output = response["message"]
            screenshot_bytes = await self.decompressGzip(base64.b64decode(user_output))
            date = datetime.today().strftime('%m-%d-%Y')
            time = datetime.today().strftime('%H:%M:%S')
            file_name = "{}_{}_screenshot.png".format(task.Callback.Host, datetime.today().strftime('%Y-%m-%d'))
            fileCreate = MythicRPCFileCreateMessage(task.Task.ID, DeleteAfterFetch = False, FileContents = screenshot_bytes, Filename = file_name, IsScreenshot = True, IsDownloadFromAgent = True, Comment = "Screenshot from {} on {} at {}".format(task.Callback.Host, date, time))
            screenshotFile = await SendMythicRPCFileCreate(fileCreate)
            await create_mythic_artifact(
                task.Task.ID,
                f"Captured screenshot {file_name}",
                "API Called",
            )
        resp = PTTaskProcessResponseMessageResponse(TaskID=task.Task.ID, Success=True)
        return resp
    
    
    async def decompressGzip(self, data):
        return zlib.decompress(data, zlib.MAX_WBITS|32)
