from unity_env import UnityEnvironment

env = UnityEnvironment()
d = env.debug_objects()
print("방:", d["rooms"])
for o in d["objects"]:
    print(" ", o["id"], o["kind"], o["room"])

# 장애물이 행동 대상에서 빠졌는지
r = env.step({"action": "MoveTo", "target": "obstacle_1"})
print("\nMoveTo(obstacle_1) →", r["success"], r["fail_reason"])
env.close()