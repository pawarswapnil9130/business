import json
import os
from typing import Any,Optional
import httpx

DOTNET_API_BASE = os.getenv("DOTNET_API_BASE_URL", "http://localhost:5000/api")


TOOL_DEFINITIONS : list[dict[str,Any]] = [
    {
        "type": "function",
        "function": {
            "name": "search_products",
            "description" : (
                "search casa enterprises wholesale platform by keyword or max price. "
                "return wholesale prices and exact stock only if customer is logged in."
            ),
            "parameters":{
                "type" : "object",
                "properties" : {
                    "query" : {
                        "type" : "string",
                        "description":"Product name , category, color, or brand (e.g. 'cotton shirt')."
                    },
                    "max_price":
                    {
                        "type":"number",
                        "description": "maximum price per piece in INR (logged-in only)."
                    },
                },
                "required":[],
            },
        },
    },
    {
        "type": "function",
        "function" : {
            "name" : "get_my_orders",
            "description" : "Fetch the logged-in customers,s recent wholesale orders and statuses.",
            "parameters" : {
                "type" : "object",
                "properties" : {},
                "required" : [], 
            },

        },
    },
    {
        "type":"function",
        "function":{
            "name" : "get_b2b_policy",
            "description" : "Get casa Enterprises B2B rules on Moq/sets,payment methods,GST,or wholesale registration.",
            "parameters": {
                "type":"object",
                "properties":{
                    "topic":{
                        "type":"string",
                        "enum" : ["moq","payments","registration","general"],
                    }
                },
                "required":["topic"],
            },
            
        },
    },
]

POLICIES = {
    "moq": "Orders are placed in Sets (typically 4 pcs per set, e.g. sizes 38, 40, 42, 44). Minimum order is 1 set per SKU.",
    "payments": "We support instant online payment via Razorpay (UPI, Cards, NetBanking) and Manual Bank Transfer (NEFT/RTGS/UPI) with proof upload.",
    "registration": "Click 'Apply for Account' in the portal header to submit your shop and GST details. Once approved, log in with Phone + OTP.",
    "general": "Casa Enterprises is a B2B wholesale apparel portal. Log in with your registered phone + OTP to view tier pricing and place set orders.",
}

def execute_tool(name: str,args:dict[str,Any],auth_header:Optional[str]) -> str:
    is_logged_in = bool(auth_header and auth_header.lower().startswith("bearer "))
    headers = {"Authorization" : auth_header} if is_logged_in else {}
    if name == "get_b2b_policy":
        topic = args.get("topic","general")
        return json.dumps({"policy" : POLICIES.get(topic,POLICIES["general"])})

    if name == "get_my_orders" :
        if not is_logged_in:
            return json.dumps({"error": "User is not logged in. Ask them to log in to view orders."})
        resp = httpx.get(f"{DOTNET_API_BASE}/customer/orders",headers=headers,timeout=10.0)
        if resp.status_code == 401 :
            return json.dumps({"error":"Session expired.please log in again."})
        resp.raise_for_status()
        return json.dumps({"orders":resp.json()[:5]})

           
    
    if name == "search_products":
          endpoint = "/customer/products" if is_logged_in else "/customer/public-showcase"
          resp = httpx.get(f"{DOTNET_API_BASE}{endpoint}", headers=headers, timeout=10.0)
          resp.raise_for_status()
          products = resp.json()
  
          q = (args.get("query") or "").strip().lower()
          max_price = args.get("max_price")
  
          matches = []
          for p in products:
              text = f"{p.get('name', '')} {p.get('category', '')} {p.get('designBrand', '')} {p.get('color', '')}".lower()
              if q and not all(word in text for word in q.split()):
                  continue
              if is_logged_in and max_price is not None and p.get("price", 0) > max_price:
                  continue
              matches.append(p)
  
          return json.dumps({
              "logged_in": is_logged_in,
              "total_matches": len(matches),
              "products": matches[:8],
          })
  
    return json.dumps({"error": f"Unknown tool: {name}"})
        
        
    




