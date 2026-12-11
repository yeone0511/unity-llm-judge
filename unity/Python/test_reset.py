from unity_env import UnityEnvironment, SCENE_TASK

env = UnityEnvironment()

for i in range(3):
    print(f"\n=== {i+1}회차 ===")
    env.reset(SCENE_TASK)
    env.run([
        "MoveTo(table_1)",
        "PickUp(key_1)",
        "MoveTo(drawer_1)",
        "Open(drawer_1)",
    ])

env.close()