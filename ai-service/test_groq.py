from groq.types import model
from groq import Groq
from pydantic_settings import BaseSettings, SettingsConfigDict

class Env(BaseSettings):
    groq_api_key: str
    model_config = SettingsConfigDict(env_file=".env")
    

client = Groq(api_key=Env().groq_api_key)

response = client.chat.completions.create(
    model="openai/gpt-oss-120b",
    messages=[
        {"role": "user", "content": "Say hello to Casa Enterprises B2B Portal in one short line."}
    ],
)

print("Groq replied:", response.choices[0].message.content)