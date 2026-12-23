import json
from typing import Any, Optional

from fastapi import FastAPI,Header
from groq import Groq
from pydantic import BaseModel
from pydantic_settings import BaseSettings,SettingsConfigDict

from app.tools import TOOL_DEFINITIONS,execute_tool

class Settings(BaseSettings):
    groq_api_key: str
    groq_model: str = "openai/gpt-oss-120b"
    model_config = SettingsConfigDict(env_file=".env", extra="ignore")


settings = Settings()
groq_client = Groq(api_key=settings.groq_api_key)

app = FastAPI(title="Casa AI Bot")
sessions: dict[str, list[dict[str, str]]] = {}
    
class ChatRequest(BaseModel) : 
    message:str
    session_id:str = "default"

class ChatResponse(BaseModel) : 
    reply:str
    session_id:str = "default"

@app.get("/health")
def health():
    return {"status" : "ok",
       "model" : settings.groq_model  }
@app.post("/chat", response_model=ChatResponse)
def chat(req:ChatRequest,authorization:Optional[str] = Header(default=None)) :
    history = sessions.get(req.session_id, [])
    messages : list[dict[str,Any]] = [
        {
            "role":"system",
            "content": (
            "You are Casa AI, the B2B Wholesale Assistant for Casa Enterprises. "
            "Always use tools to look up real products, orders, or policies—never guess prices, stock, URLs, phone numbers, or emails. "
            "Your portal uses Phone + OTP login only (no password login). "
            "Keep replies short, clean, and chat-friendly: use short bullet points, NO wide Markdown tables, and max 5-6 lines unless asked for detai            ls."
            ),
        },
        *history,
        {
            "role":"user",
            "content":req.message
        },
    ]
    reply_text = ""
    for _ in range(4):
        completion = groq_client.chat.completions.create(
            model=settings.groq_model,
            messages = messages,
            tools=TOOL_DEFINITIONS,
            tool_choice="auto",
       )
        msg = completion.choices[0].message
        if not msg.tool_calls:
            reply_text = (msg.content or "").strip()
            break
        messages.append({
            "role":"assistant",
            "content":msg.content or "",
            "tool_calls":[
                {
                    "id":tc.id,
                    "type":"function",
                    "function":{"name":tc.function.name,
                    "arguments":tc.function.arguments},
                }
                for tc in msg.tool_calls
            ],
        })
        for tc in msg.tool_calls:
            args = json.loads(tc.function.arguments or "{}")
            result = execute_tool(tc.function.name,args,authorization)
            messages.append({
                "role":"tool",
                "tool_call_id":tc.id,
                "content":result,
            })
    if not reply_text:
        reply_text="I couldn't complete that request right now. please try again."
        
    history.append({"role":"user","content":req.message})
    history.append({"role":"assistant","content":reply_text})
    sessions[req.session_id] = history[-16:]
    return ChatResponse(reply=reply_text,session_id=req.session_id)    

