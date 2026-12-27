import asyncio
import os
import discord

DISCORD_TOKEN = os.environ["DISCORD_TOKEN"]
RADIO_CHANNEL_ID = int(os.environ["RADIO_CHANNEL_ID"])
ADMIN_USER_ID = int(os.environ["ADMIN_USER_ID"])
TELNET_HOST = os.environ["TELNET_HOST"]
TELNET_PORT = int(os.environ.get("TELNET_PORT", "33061"))
TELNET_PASSWORD = os.environ["TELNET_PASSWORD"]


async def send_telnet_command(command_line: str) -> str:
    reader, writer = await asyncio.wait_for(
        asyncio.open_connection(TELNET_HOST, TELNET_PORT), timeout=8.0
    )
    try:
        await asyncio.sleep(0.4)
        writer.write((TELNET_PASSWORD + "\r\n").encode("utf-8"))
        await writer.drain()
        await asyncio.sleep(0.4)
        writer.write((command_line.strip() + "\r\n").encode("utf-8"))
        await writer.drain()
        await asyncio.sleep(0.5)
        writer.write(b"exit\r\n")
        await writer.drain()
        data = await asyncio.wait_for(reader.read(4096), timeout=4.0)
        return data.decode("utf-8", errors="replace")
    finally:
        writer.close()
        await writer.wait_closed()


intents = discord.Intents.default()
intents.message_content = True
client = discord.Client(intents=intents)


@client.event
async def on_ready():
    print(f"Woodbury News Radio connected as {client.user}")


@client.event
async def on_message(message: discord.Message):
    if message.author.bot or message.channel.id != RADIO_CHANNEL_ID:
        return

    text = message.content.replace("\r", " ").replace("\n", " ").strip()
    if not text:
        return

    if text.startswith("!cmd "):
        if message.author.id != ADMIN_USER_ID:
            await message.reply("Admin ID required for server commands.")
            return
        raw_cmd = text[5:].strip()
        if not raw_cmd:
            return
        await send_telnet_command(raw_cmd)
        await message.add_reaction("\u2705")
        return

    safe_author = message.author.display_name.replace('"', "'")
    safe_msg = text.replace('"', "'")
    await send_telnet_command(f'say "[Radio] {safe_author}: {safe_msg}"')


client.run(DISCORD_TOKEN)
