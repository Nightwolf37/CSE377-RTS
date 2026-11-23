# CSE-377 Agentic Multiplayer RTS Project Context

## 1. Project Overview
This project is an Age-of-Empires-inspired multiplayer Real-Time Strategy (RTS) game built in Unity. It features a custom AI Strategic Commander powered by an LLM via a Model Context Protocol (MCP) server. The AI assists the player by analyzing the game state, using Retrieval-Augmented Generation (RAG) for game knowledge, and proposing structured action plans that require Human-in-the-Loop (HITL) approval before execution.

## 2. Tech Stack
*   **Game Engine:** Unity 6 (3D Project)
*   **Language:** C#
*   **Networking:** Photon Fusion 2.x (Recommended) or Photon PUN 2
*   **AI Architecture:** Python 3.10+ (MCP Server), LLM with tool-calling capabilities.
*   **RAG Store:** FAISS / Chroma / SQLite (Local implementation)
*   **Data Formats:** JSON / JSON Schema for Game Snapshots and Action Plans.

## 3. Core Gameplay Mechanics

### 3.1 Economy System
*   **Resources (4):** Wood, Iron, Food, Gold.
*   **Resource Nodes:** 
    *   Trees (Wood): 1 worker slot per tree. Continuous harvesting; workers auto-move to the next tree.
    *   Iron/Gold Veins: 4 worker slots per vein.
*   **Farms (Food):** Constructed building. Infinite food source, handles up to 4 worker slots.
*   **Population:** Managed by House buildings (+5 per house).

### 3.2 Buildings
*   **Town Center (T1):** Base spawn. Trains Workers. 2500 HP. Win condition: Destroy enemy Town Center.
*   **Town Center (T2):** Upgraded age. 3500 HP. Costs 400 Wood, 200 Iron, 150 Gold. Unlocks high-tier buildings.
*   **House:** 50 Wood, 20 Iron. 400 HP.
*   **Farm:** 100 Wood, 50 Iron. 500 HP.
*   **Barracks (T1):** 200 Wood, 100 Iron. 1200 HP. Trains Swordsman, Archer.
*   **Barracks (T2):** 100 Wood, 100 Iron, 50 Gold (Upgrade cost). 1500 HP. Unlocks Spearman (Requires TC T2).
*   **Stables:** 250 Wood, 150 Iron, 50 Gold. 1400 HP. Trains Cavalry (Requires TC T2).
*   **Engineer:** 300 Wood, 200 Iron, 100 Gold. 1400 HP. Trains Catapult, Trebuchet (Requires TC T2).

### 3.3 Units & Combat
*   **Worker:** 50 Food. 50 HP / 3 DMG / 4 SPD. Gathers and builds.
*   **Swordsman:** 60 Food, 20 Iron. 120 HP / 12 DMG / 4.5 SPD.
*   **Archer:** 50 Food, 30 Iron. 80 HP / 15 DMG / 4.0 SPD.
*   **Spearman:** 60 Food, 40 Iron. 100 HP / 8 DMG / 4.5 SPD. (Deals 3x DMG to Cavalry).
*   **Cavalry:** 80 Food, 40 Iron, 20 Gold. 180 HP / 14 DMG / 7.0 SPD.
*   **Catapult:** 100 Food, 100 Iron, 50 Gold. 150 HP / 40 DMG / 2.0 SPD. (Splash damage).
*   **Trebuchet:** 150 Food, 150 Iron, 100 Gold. 200 HP / 75 DMG / 1.5 SPD. (Long-range base destroyer).

## 4. Architectural & Safety Rules (CRITICAL)

### 4.1 Multiplayer Authority
*   All state changes (resources, health, positions) MUST be synchronized via Photon.
*   AI commands must pass through the exact same authoritative game logic as player commands.

### 4.2 AI Limitations & Security
*   **No Direct Execution:** The AI cannot execute commands directly. It MUST output a JSON `ActionPlan`.
*   **Human-In-The-Loop:** The proposed `ActionPlan` must be presented to the player in a UI. The player must click "APPROVE" or "REJECT".
*   **Deterministic Validation:** Before executing an approved plan, a C# `GameActionValidator` must check if the player still has the required resources, population, and tech.
*   **Fog of War Strictness:** The AI gateway must NEVER receive hidden enemy data. Snapshots sent to the AI must pre-filter units/buildings invisible to the player.

### 4.3 MCP Tools Structure
The AI must interact with the game state using discrete tools, not giant context dumps. Examples:
*   `get_player_resources()`
*   `get_army_status()`
*   `get_visible_enemies()`
*   `get_technology_status()`
*   `search_game_knowledge()` (RAG)