import json, re, time, glob
from unity_env import UnityEnvironment

LOG_PATH = glob.glob('LLM_logs/2026-10-22_pilot2c/*ep_L3_013*')[0]
TASK_PATH = '../12_task_generator/oracle_verified_tasks/L3/Task_L3_013.json'
DELAY = 2.0   # 행동 사이 간격(초)

try:
    from main import load_task_file
    def load_task(path):
        return load_task_file(path)[0]
except Exception:
    def load_task(path):
        data = json.load(open(path))
        return data.get('task', data) if isinstance(data, dict) else data

def parse(action):
    if isinstance(action, dict):
        return action
    m = re.match(r'(\w+)\((.*)\)', action.strip())
    name, args = m.group(1), [a.strip() for a in m.group(2).split(',') if a.strip()]
    msg = {'action': name}
    if args:
        msg['target'] = args[0]
    if len(args) > 1:
        msg['tool' if name == 'Unlock' else 'place'] = args[1]
    return msg

print('로그:', LOG_PATH)
log = json.load(open(LOG_PATH))
env = UnityEnvironment()
env.reset(load_task(TASK_PATH))
input('Unity에 과제가 로드됐어요. 녹화를 시작했으면 Enter를 누르세요...')

for s in log['steps']:
    msg = parse(s['action'])
    resp = env.step(msg, count_step=(s.get('actor') != 'oracle'))
    print(s.get('step'), s.get('actor'), s['action'], '→', resp.get('success'), resp.get('fail_reason'))
    time.sleep(DELAY)

env.close()