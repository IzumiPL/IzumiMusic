import os

def main():
    PATH = "C:\Projects\C#\IzumiMusic\README.md"
    with open(PATH, "r", encoding="utf-8") as file:
        content = file.readlines()
    
    newContent = []
    for line in content:
        newContent.append(line.replace("，", ",").replace("。", ""))
        
    with open (PATH.replace("README.md", "README_RES.md"), "a", encoding="utf-8") as file:
        file.writelines(newContent)
        
    ...

if __name__ == '__main__':
    main()