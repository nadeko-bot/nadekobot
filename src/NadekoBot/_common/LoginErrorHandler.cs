#nullable disable
using System.Net;

namespace NadekoBot.Common;

public static class LoginErrorHandler
{
    public static void Handle(Exception ex, BotPlatform platform)
    {
        if (ex is not HttpException http)
        {
            Log.Fatal(ex, "A fatal error has occurred while attempting to connect to {Platform}", platform);
            return;
        }

        switch (http.HttpCode)
        {
            case HttpStatusCode.Unauthorized:
                Log.Error("Your {Platform} bot token is wrong.\n"
                          + "You can find the bot token in the settings of your application.\n"
                          + "Fix your token in the credentials file and restart the bot", platform);
                break;

            case HttpStatusCode.BadRequest:
                Log.Error("Something has been incorrectly formatted in your credentials file.\n"
                          + "Use the JSON Guide as reference to fix it and restart the bot");
                Log.Error("If you are on Linux, make sure Redis is installed and running");
                break;

            case HttpStatusCode.RequestTimeout:
                Log.Error("The request timed out. Make sure you have no external program blocking the bot "
                          + "from connecting to the internet");
                break;

            case HttpStatusCode.ServiceUnavailable:
            case HttpStatusCode.InternalServerError:
                Log.Error("{Platform} is having internal issues. Please, try again later", platform);
                break;

            case HttpStatusCode.TooManyRequests:
                Log.Error("Your bot has been ratelimited by {Platform}. Please, try again later.\n"
                          + "Global ratelimits usually last for an hour", platform);
                break;

            default:
                Log.Warning("An error occurred while attempting to connect to {Platform}", platform);
                break;
        }

        Log.Fatal(ex, "Fatal error occurred while loading credentials");
    }
}
