#include "pch.h"
#include "UObject.h"
#include "GameFunctions.h"
#include "UClass.h"
#include "../Runtime.h"

string UObject::GetPathName() const
{
    string res = this->GetName();
    for (auto outer = this->Outer; outer; outer = outer->Outer)
    {
        res = (outer->GetName() + "." + res);
    }

    return res;
}

string UObject::GetPackageName() const
{
    for (auto outer = this->Outer; outer; outer = outer->Outer)
    {
        if (outer->Class->GetPathName() == "Core.Package")
        {
            return outer->GetName();
        }
    }

    return "";
}

string UObject::GetPackageNameManaged() const
{
    string packageName = this->GetPackageName();
    if (packageName == "Core")
    {
        return "BmSDK";
    }

    return "BmSDK." + packageName;
}

bool UObject::IsA(class UClass* classObj) const
{
    if (classObj)
    {
        for (UClass* superClass = (UClass*)(this->Class); superClass;
            superClass = (UClass*)(superClass->SuperStruct))
        {
            if (superClass == classObj)
            {
                return true;
            }
        }
    }

    return false;
}

UObject* UObject::FindObject(class UClass* classObj, UObject* outer, const string& pathName,
    bool exactClass)
{
    // Origins has not yet had StaticFindObject mapped.  The object table is
    // verified at runtime, so use a read-only linear scan while generating the
    // first Origins wrapper set.
    if (Runtime::GObjects == nullptr) return nullptr;

    for (INT i = 0; i < Runtime::GObjects->Num; ++i)
    {
        auto object = Runtime::GObjects->ElementAt(i);
        if (object == nullptr || object->Index != i) continue;
        if (outer != reinterpret_cast<UObject*>(-1) && object->Outer != outer) continue;
        if (object->GetPathName() != pathName) continue;

        if (classObj != nullptr)
        {
            const bool classMatches = exactClass
                ? object->Class == classObj
                : object->IsA(classObj);
            if (!classMatches) continue;
        }

        return object;
    }

    return nullptr;
}

class UClass* UObject::FindClass(const string& classPath)
{
    return (UClass*)FindObject(nullptr, (UObject*)-1, classPath, false);
}
