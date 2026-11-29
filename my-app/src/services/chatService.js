import axios from "axios";
import { API_ENDPOINTS } from "../config/api";

export async function sendChatMessage(message) {
  const response = await axios.post(API_ENDPOINTS.CHAT, { message });
  return response.data;
}